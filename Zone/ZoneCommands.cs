using System.Net;
using System.Text;
using LoginServer.Login;
using LoginServer.Soe;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// Admin/GM command permission levels, mirroring the reference
/// (<c>handlers/commands/types.ts:17-22</c> <c>PermissionLevels</c>). A command runs only when its
/// required level is &lt;= the session's <see cref="ZoneSession.PermissionLevel"/>.
/// </summary>
internal enum PermissionLevel : byte
{
    Default = 0,
    Moderator = 1,
    Admin = 2,
    Dev = 3,
}

/// <summary>
/// The <c>Command.ExecuteCommand</c> (<c>0x09</c> sub <c>0x0042</c>) dispatcher and command
/// registry — the port of the reference's chat/F8-console command path
/// (<c>handlers/commands/commandhandler.ts</c>), which is how every admin/GM action is driven.
///
/// <para>
/// <b>Inbound body</b> (<c>ClientProtocol_1087/command.ts:251-258</c>): after the three opcode
/// bytes (<c>09 42 00</c>) comes <c>uint32 commandHash</c> then a length-prefixed
/// <c>string arguments</c> (u32 byte-count + UTF-8), the same String8 shape
/// <see cref="PacketWriter.WriteString"/> emits.
/// </para>
/// <para>
/// <b>Lookup</b> is by <see cref="Flhash"/> of the UPPER-CASED command name — h1emu's <c>flhash</c>
/// (<c>utils/utils.ts:1321</c>), ported byte-for-byte so a hash computed here matches the one the
/// client sends. A miss is silent (logged, no reply); a wrong hash cannot be recovered.
/// </para>
/// <para>
/// <b>Permission gate</b>: <see cref="ZoneAdmin.ResolveOnLogin"/> decides the level at login from
/// <c>H1Z1_ADMINS</c>, the account file's <c>AdminLevel</c>, or the remote address being local.
/// A refused command now ANSWERS — round 21 logged the refusal server-side and sent the player
/// nothing, which from the console looks the same as a broken server.
/// </para>
/// <para>
/// <b>ROUND 22 — the thing that made typed commands actually arrive.</b> The 1087 client forwards
/// only names it knows, and it learns them from <c>Command.AddWorldCommand</c>; an unknown name
/// collapses to <c>flhash("HELP")</c> with EMPTY arguments (`findings.md:6681`). Round 21 shipped
/// only the reference implementation's 172 names, so half of this registry was unreachable from the console. See
/// <see cref="ZoneAdmin.WorldCommandNames"/>, which now feeds that burst, and
/// <see cref="RegisteredNames"/>, which is what it appends.
/// </para>
/// </summary>
internal static class ZoneCommands
{
    /// <summary>ExecuteCommand sub-opcode (u16 LE) under base <c>0x09</c>.</summary>
    public const ushort ExecuteCommandSub = 0x0042;

    /// <summary>
    /// <c>Command.ZoneExecuteCommand</c> (<c>0x09 0x0043</c>) — the zone variant, same two fields
    /// (<c>ClientProtocol_1087\command.ts:259-268</c>, and <c>registrations.md:84</c> confirms the
    /// client registers it). No capture contains one and this client has never been observed
    /// sending it, but it costs one line to answer identically instead of logging
    /// "no handler, ignored" at the exact moment somebody finally types into a zone console.
    /// </summary>
    public const ushort ZoneExecuteCommandSub = 0x0043;

    /// <param name="KeepCase">
    /// ROUND 25: the reference's own <c>keepCase</c> flag (<c>handlers/commands/types.ts:31</c>).
    /// The dispatcher lower-cases arguments before splitting them, which is right for every
    /// command that takes an id or a keyword and WRONG for the six that carry human text —
    /// <c>/alert</c>, <c>/globalalert</c>, <c>/whisper</c>, <c>/r</c>, <c>/deepcover</c>,
    /// <c>/reboot</c>. Before this flag, "/alert Server restarting in 5" reached the player as
    /// "server restarting in 5".
    /// </param>
    private sealed record Command(
        string Name,
        PermissionLevel PermissionLevel,
        string Usage,
        Func<ZoneSession, string[], List<byte[]>> Execute,
        bool KeepCase = false);

    /// <summary>
    /// Registration order, for <c>/help</c> and for the AddWorldCommand set. <b>Declared before
    /// <see cref="Registry"/> on purpose</b> — static field initialisers run in declaration order,
    /// and <c>BuildRegistry</c> writes into this list while it runs.
    /// </summary>
    private static readonly List<Command> Ordered = [];

    /// <summary>ROUND 27: the names <see cref="BuildRegistry"/> refused because they are Just
    /// Survive commands (<see cref="ZoneAdminCommands.JustSurviveNames"/>). Reported at boot and
    /// asserted in <c>--selftest-console</c>, so "pruned, not deleted" is visible from a log.
    /// </summary>
    private static readonly List<string> Pruned = [];

    /// <summary>flhash(NAME) -> handler, built once. Names are upper-cased before hashing exactly
    /// as <c>indexCommands</c> does (<c>commandhandler.ts:49</c>).</summary>
    private static readonly Dictionary<uint, Command> Registry = BuildRegistry();

    /// <summary>Every registered name, in registration order. This is what
    /// <see cref="ZoneAdmin.WorldCommandNames"/> appends to the <c>AddWorldCommand</c> burst so the
    /// client will forward them, and what <c>/help</c> lists.</summary>
    internal static readonly string[] RegisteredNames = BuildNames();

    internal static int CommandCount => Registry.Count;

    /// <summary>ROUND 27: the Just Survive names this build did not register, in table order.</summary>
    internal static IReadOnlyList<string> PrunedNames
    {
        get
        {
            _ = Registry.Count;
            return Pruned;
        }
    }

    private static Dictionary<uint, Command> BuildRegistry()
    {
        var registry = new Dictionary<uint, Command>();

        void Register(Command command)
        {
            // ROUND 27 — the one gate that prunes the console. The reference registry this server
            // ported in round 25 is h1emu's, and h1emu serves Just Survive as well as King of the
            // Kill: base building, zombies, IEDs, crafting and a survival weather toolbox all
            // arrived with it, and every one of them answered "…is not implemented on this
            // server" while padding the /help page. ZoneAdminCommands.JustSurviveNames names them
            // and this line drops them — from the registry, from /help, and (because the burst is
            // built from the registry) from the client's autocomplete. The BODIES stay compiled;
            // ZoneAdminCommands.RegisterJustSurviveCommands = true brings every one of them back.
            // ROUND 29 added the second half of the same gate: the six survival weather commands
            // are pruned by ZoneAdminCommands.PruneWeatherToys on their own, so a bisect that
            // turns the Just Survive names back on does NOT hand a King of the Kill player a live
            // sky editor. ZoneSky owns the sky; the console must not be able to move it.
            if (ZoneAdminCommands.IsPruned(command.Name))
            {
                Pruned.Add(command.Name);
                return;
            }

            registry[Flhash(command.Name.ToUpperInvariant())] = command;
            Ordered.Add(command);
        }

        // ---- world / position -------------------------------------------------------------
        Register(new Command("tp", PermissionLevel.Moderator,
            "/tp <x> <y> <z> | /tp <name>  — teleport; ~ keeps an axis", Teleport));
        // r22-loot-reachability, ONE LINE: the densest places in the world this boot built.
        Register(new Command("loot", PermissionLevel.Moderator,
            "/loot [n]  — list the densest places on Z2, or teleport to one",
            ZoneDropPoint.LootCommand));
        Register(new Command("where", PermissionLevel.Default,
            "/where  — your position, formatted as a /tp you can paste back", ZoneAdmin.Where));
        Register(new Command("location", PermissionLevel.Default,
            "/location  — alias of /where (the reference implementation's name for it)", ZoneAdmin.Where));
        Register(new Command("speed", PermissionLevel.Moderator,
            "/speed <multiplier>  — movement speed", ZoneSpeed.SpeedCommand));

        // ---- items ------------------------------------------------------------------------
        Register(new Command("give", PermissionLevel.Admin,
            "/give <itemDefinitionId> [count]  — e.g. /give 2088", Give));
        Register(new Command("additem", PermissionLevel.Admin,
            "/additem <itemDefinitionId> [count]  — alias of /give (the reference implementation's name)", Give));
        Register(new Command("drop", PermissionLevel.Admin,
            "/drop <guid|index|hand>  — drop a carried item ('hand' = whatever is drawn)", Drop));
        Register(new Command("dropstack", PermissionLevel.Admin,
            "/dropstack <itemDefinitionId|index>  — ROUND 38: replays the CLIENT's own Drop bytes "
                + "(ad2b option 4, itemCount 1, intParamsA {1, stack}) through the real reader",
            DropStack));

        // ---- match flow. One line each; the bodies live in ZoneMatchFlowCommands. ----------
        Register(new Command("startmatch", PermissionLevel.Admin,
            "/startmatch [seconds]  — open the lobby countdown NOW",
            ZoneMatchFlowCommands.StartMatch));
        Register(new Command("lobby", PermissionLevel.Admin,
            "/lobby [seconds]  — back to the staging lobby (resets a running match)",
            ZoneMatchFlowCommands.Lobby));
        Register(new Command("kotkdrop", PermissionLevel.Admin,
            "/kotkdrop  — skip the countdown, drop everyone now",
            ZoneMatchFlowCommands.ForceDrop));
        Register(new Command("endmatch", PermissionLevel.Admin,
            "/endmatch  — end the match now", ZoneMatchFlowCommands.EndMatch));
        Register(new Command("matchstatus", PermissionLevel.Moderator,
            "/matchstatus  — phase, countdown, roster, ring", ZoneMatchFlowCommands.Status));
        Register(new Command("gas", PermissionLevel.Admin,
            "/gas start|stop|status  — the ring on its own", ZoneMatchFlowCommands.Gas));

        // ---- combat / body ------------------------------------------------------------------
        Register(new Command("hurt", PermissionLevel.Admin,
            "/hurt [amount]  — damage yourself", ZoneCombat.HurtCommand));
        Register(new Command("combat", PermissionLevel.Admin,
            "/combat  — weapon and health state", ZoneCombat.StatusCommand));
        Register(new Command("heal", PermissionLevel.Admin,
            "/heal [amount]  — restore health (default full)", ZoneAdmin.Heal));
        // ROUND 23: RENAMED from "god". The 2017 client owns a built-in `god` and refuses ours —
        // client/Logs\AdminCommands.log, 2026-08-20 21:16:24, the ENTIRE file:
        //   "Server sent __sendworldcommand (god) that conflicts with a local command"
        // A refused name is not merely un-registered, it emits NO packet when typed, so /god was
        // dead in the console. `godmode` is not in the client's command-string block
        // (H1Z1.exe .rdata 0x217b... — `god`, `respawn`, `location`, `loc`, `warp`, `outfit`,
        // `whitelist`, `item`, `currency` … are; `godmode` is not) and the reference implementation's 172 do not use
        // it either, so it collides with nobody. /superman stays as the reference implementation's alias — it is
        // in the reference's 172 and produced no refusal line in the same session.
        Register(new Command("godmode", PermissionLevel.Admin,
            "/godmode [on|off]  — invulnerability (the client owns the name \"god\")",
            ZoneAdmin.God));
        Register(new Command("superman", PermissionLevel.Admin,
            "/superman  — alias of /godmode (the reference implementation's name for it)", ZoneAdmin.God));
        Register(new Command("slay", PermissionLevel.Admin,
            "/slay [name]  — kill yourself, or a named player", ZoneAdmin.Slay));
        // ROUND 39 (r39-npc) — "we need to be able to spawn an NPC and shoot it to practice killing
        // other players". A PRACTICE TARGET, not a zombie: /spawnnpc stays pruned (KOTK has no
        // NPC system), and this spawns a second server-side CHARACTER — the client sees a remote
        // player, and the hit -> damage -> death chain is the player one. Bodies: ZonePracticeTarget.
        Register(new Command("target", PermissionLevel.Admin,
            "/target [remove|status]  — spawn a practice target (a remote player) in front of you; "
                + "shoot it, it dies like a player",
            ZonePracticeTarget.Command));

        // ---- vehicles. The reference's own console registry has `spawnvehicle`; `spawncar` is
        // the word every click-test plan since round 12 has used, so both are registered.
        Register(new Command("spawncar", PermissionLevel.Admin,
            "/spawncar [offroader|pickup|policecar|atv|parachute]", SpawnCarCommand));
        Register(new Command("spawnvehicle", PermissionLevel.Admin,
            "/spawnvehicle [type]  — alias of /spawncar", SpawnCarCommand));

        // ---- server / people ---------------------------------------------------------------
        Register(new Command("players", PermissionLevel.Moderator,
            "/players  — who is connected, where, and how healthy", ZoneAdmin.Players));
        Register(new Command("kick", PermissionLevel.Moderator,
            "/kick <name|index> [reason]  — drop a player", ZoneAdmin.Kick));
        // ROUND 25: /time is now the reference's SETTER as well as round 22's report. The client
        // forwards one name, and on the reference /time <hour> is what it does; the report form
        // (no arguments) stays Default, the setter checks Admin inside.
        Register(new Command("time", PermissionLevel.Default,
            "/time [hour]  — clock report; with an hour, set the in-game time (Admin)",
            ZoneAdminCommands.Time));
        Register(new Command("whoami", PermissionLevel.Default,
            "/whoami  — your account, skins, scrap and stats", ZoneAccounts.WhoAmI));
        Register(new Command("rename", PermissionLevel.Default,
            "/rename <name>  — rename your character", ZoneAccounts.Rename));

        // =========================================================================================
        // ROUND 25 (r25-console-oracle) — "it also had some extra commands in the console".
        //
        // Everything below is a name the REFERENCE server registers and this one did not answer.
        // The oracle is out\refsessions\20260821-193623\packets.log: 124 Command.AddWorldCommand
        // packets in the login burst, and the reference's own /help reply naming 126 commands.
        // 49 of those names were not even ON the wire here, so the client swallowed them; the
        // rest answered "not implemented". Each one below now runs on this server's own
        // mechanics, or says which subsystem it would need. Bodies: ZoneAdminCommands.cs.
        // =========================================================================================

        // ---- information ----------------------------------------------------------------------
        Register(new Command("console", PermissionLevel.Default,
            "/console  — confirm the console round trip", ZoneAdminCommands.Console_));
        Register(new Command("me", PermissionLevel.Default,
            "/me  — your character, transient and session ids", ZoneAdminCommands.Me));
        Register(new Command("clientinfo", PermissionLevel.Default,
            "/clientinfo  — what your client has been sent", ZoneAdminCommands.ClientInfo));
        Register(new Command("serverinfo", PermissionLevel.Default,
            "/serverinfo [mem]  — uptime, players, world census", ZoneAdminCommands.ServerInfo));
        Register(new Command("spawninfo", PermissionLevel.Default,
            "/spawninfo  — the drop point and where you are", ZoneAdminCommands.SpawnInfo));
        Register(new Command("netstats", PermissionLevel.Default,
            "/netstats  — your session's network state", ZoneAdminCommands.NetStats));
        Register(new Command("ping", PermissionLevel.Default,
            "/ping  — how long ago you were last heard from", ZoneAdminCommands.Ping));
        Register(new Command("stats", PermissionLevel.Default,
            "/stats  — kills, health, who is alive", ZoneAdminCommands.Stats));
        Register(new Command("combatlog", PermissionLevel.Default,
            "/combatlog  — your combat state, on screen", ZoneAdminCommands.CombatLog));
        Register(new Command("pop", PermissionLevel.Admin,
            "/pop  — how many players are online", ZoneAdminCommands.Pop));

        // ---- body / self ------------------------------------------------------------------------
        Register(new Command("suicide", PermissionLevel.Default,
            "/suicide  — die (the client owns \"respawn\", so this is the forwardable name)",
            ZoneAdminCommands.Suicide));
        Register(new Command("gm", PermissionLevel.Moderator,
            "/gm  — alias of /godmode", ZoneAdmin.God));
        Register(new Command("emote", PermissionLevel.Default,
            "/emote <name>  — play an emote animation", ZoneAdminCommands.Emote));
        Register(new Command("emotelist", PermissionLevel.Default,
            "/emotelist  — the 102 emote names", ZoneAdminCommands.EmoteList));
        Register(new Command("titan", PermissionLevel.Admin,
            "/titan  — 20x scale", ZoneAdminCommands.Titan));
        Register(new Command("rat", PermissionLevel.Admin,
            "/rat  — 0.2x scale", ZoneAdminCommands.Rat));
        Register(new Command("poutine", PermissionLevel.Admin,
            "/poutine  — 20 x 5 x 20", ZoneAdminCommands.Poutine));
        Register(new Command("normalsize", PermissionLevel.Admin,
            "/normalsize  — back to 1x", ZoneAdminCommands.NormalSize));
        Register(new Command("changemodel", PermissionLevel.Admin,
            "/changemodel <modelId|deer|wolf|bear|…>  — replace your base model",
            ZoneAdminCommands.ChangeModel));

        // ---- chat ---------------------------------------------------------------------------------
        Register(new Command("whisper", PermissionLevel.Default,
            "/whisper <name> <message>  — a private line", ZoneAdminCommands.Whisper,
            KeepCase: true));
        Register(new Command("r", PermissionLevel.Default,
            "/r <message>  — reply to the last whisper", ZoneAdminCommands.Reply, KeepCase: true));
        Register(new Command("mute", PermissionLevel.Default,
            "/mute <name>  — stop hearing one player", ZoneAdminCommands.Mute));
        Register(new Command("unmute", PermissionLevel.Default,
            "/unmute <name>", ZoneAdminCommands.Unmute));
        Register(new Command("globalmute", PermissionLevel.Moderator,
            "/globalmute <name> [minutes] [reason]", ZoneAdminCommands.GlobalMute));
        Register(new Command("globalunmute", PermissionLevel.Moderator,
            "/globalunmute <name>", ZoneAdminCommands.GlobalUnmute));
        Register(new Command("alert", PermissionLevel.Admin,
            "/alert <message>  — a TextAlert to everybody", ZoneAdminCommands.Alert,
            KeepCase: true));
        Register(new Command("globalalert", PermissionLevel.Admin,
            "/globalalert <message>", ZoneAdminCommands.GlobalAlert, KeepCase: true));

        // ---- moving people --------------------------------------------------------------------------
        Register(new Command("tphere", PermissionLevel.Moderator,
            "/tphere <name>  — bring a player to you", ZoneAdminCommands.TeleportHere));
        Register(new Command("tpto", PermissionLevel.Moderator,
            "/tpto <name>  — go to a player", ZoneAdminCommands.TeleportTo));
        Register(new Command("move", PermissionLevel.Moderator,
            "/move [up|down|north|south|east|west] [distance] [player]", ZoneAdminCommands.Move));
        Register(new Command("parachute", PermissionLevel.Admin,
            "/parachute [name]  — 700 units up, with a chute", ZoneAdminCommands.Parachute));
        Register(new Command("vanish", PermissionLevel.Moderator,
            "/vanish  — hide from other players", ZoneAdminCommands.Vanish));
        Register(new Command("deepcover", PermissionLevel.Admin,
            "/deepcover <name>  — rename and vanish", ZoneAdminCommands.DeepCover,
            KeepCase: true));
        Register(new Command("d", PermissionLevel.Moderator,
            "/d  — drop yourself back to character select", ZoneAdminCommands.Disconnect));
        Register(new Command("debug", PermissionLevel.Moderator,
            "/debug  — toggle this session's verbose flag", ZoneAdminCommands.Debug));

        // ---- items ------------------------------------------------------------------------------------
        Register(new Command("kit", PermissionLevel.Admin,
            "/kit [pvp|guns|ammo|meds|armour|throwables]  — a loadout in one line",
            ZoneAdminCommands.Kit));
        Register(new Command("testkit", PermissionLevel.Admin,
            "/testkit  — alias of /kit pvp", ZoneAdminCommands.TestKit));
        Register(new Command("addcontaineritem", PermissionLevel.Admin,
            "/addcontaineritem <id> [count]  — into your carried container",
            ZoneAdminCommands.AddContainerItem));
        Register(new Command("addallitems", PermissionLevel.Dev,
            "/addallitems [n]  — one of every roster item (capped)",
            ZoneAdminCommands.AddAllItems));
        Register(new Command("getinventory", PermissionLevel.Moderator,
            "/getinventory [name]  — a player's loadout and bag",
            ZoneAdminCommands.GetInventory));
        Register(new Command("spawn", PermissionLevel.Admin,
            "/spawn vehicle <type> | /spawn item <id> [count]", ZoneAdminCommands.Spawn));
        Register(new Command("sv", PermissionLevel.Admin,
            "/sv [type]  — the reference's own alias of /spawncar", SpawnCarCommand));

        // ---- world ------------------------------------------------------------------------------------
        Register(new Command("findloot", PermissionLevel.Moderator,
            "/findloot <itemDefinitionId> [range]  — where that item is lying",
            ZoneAdminCommands.FindLoot));
        Register(new Command("respawnloot", PermissionLevel.Admin,
            "/respawnloot  — put every picked-up item back", ZoneAdminCommands.RespawnLoot));
        Register(new Command("spawnloot", PermissionLevel.Admin,
            "/spawnloot  — alias of /respawnloot", ZoneAdminCommands.RespawnLoot));
        Register(new Command("despawnobjects", PermissionLevel.Admin,
            "/despawnobjects  — clear your view so the world re-streams",
            ZoneAdminCommands.DespawnObjects));
        Register(new Command("respawnvehicles", PermissionLevel.Admin,
            "/respawnvehicles  — the vehicle census", ZoneAdminCommands.RespawnVehicles));
        Register(new Command("lootrespawntimer", PermissionLevel.Admin,
            "/lootrespawntimer  — loot sweeper state",
            (s, a) => ZoneAdminCommands.RespawnTimer(s, a, "loot")));
        Register(new Command("npcrespawntimer", PermissionLevel.Admin,
            "/npcrespawntimer  — no NPCs on this server",
            (s, a) => ZoneAdminCommands.RespawnTimer(s, a, "NPC")));
        Register(new Command("vehiclerespawntimer", PermissionLevel.Admin,
            "/vehiclerespawntimer  — vehicle placement is boot-time",
            (s, a) => ZoneAdminCommands.RespawnTimer(s, a, "vehicle")));

        // ---- sky and clock ------------------------------------------------------------------------------
        Register(new Command("speedtime", PermissionLevel.Admin,
            "/speedtime <multiplier>  — day/night cycle speed", ZoneAdminCommands.SpeedTime));
        Register(new Command("freezetime", PermissionLevel.Admin,
            "/freezetime  — stop or start the sky clock", ZoneAdminCommands.FreezeTime));
        Register(new Command("weather", PermissionLevel.Admin,
            "/weather <clear|rain|fog|storm|night>", ZoneAdminCommands.Weather));
        Register(new Command("desiredweather", PermissionLevel.Admin,
            "/desiredweather <field> <value>", ZoneAdminCommands.WeatherValue));
        Register(new Command("weathervalue", PermissionLevel.Dev,
            "/weathervalue <field> <value>", ZoneAdminCommands.WeatherValue));
        Register(new Command("randomweather", PermissionLevel.Admin,
            "/randomweather", ZoneAdminCommands.RandomWeather));
        Register(new Command("dynamicweather", PermissionLevel.Admin,
            "/dynamicweather  — not implemented, see /weather",
            ZoneAdminCommands.DynamicWeather));
        Register(new Command("savecurrentweather", PermissionLevel.Admin,
            "/savecurrentweather  — print the overrides as code",
            ZoneAdminCommands.SaveCurrentWeather));

        // ---- server ------------------------------------------------------------------------------------
        Register(new Command("save", PermissionLevel.Admin,
            "/save  — flush every account record now", ZoneAdminCommands.Save));
        Register(new Command("savecharacters", PermissionLevel.Admin,
            "/savecharacters  — alias of /save", ZoneAdminCommands.Save));
        Register(new Command("savevehicles", PermissionLevel.Admin,
            "/savevehicles  — vehicles are not persisted", ZoneAdminCommands.SaveVehicles));
        Register(new Command("nextsave", PermissionLevel.Admin,
            "/nextsave", ZoneAdminCommands.NextSave));
        Register(new Command("disablesave", PermissionLevel.Admin,
            "/disablesave", ZoneAdminCommands.DisableSave));
        Register(new Command("enablesave", PermissionLevel.Admin,
            "/enablesave", ZoneAdminCommands.EnableSave));
        Register(new Command("serverlock", PermissionLevel.Admin,
            "/serverlock  — refuse new non-admin logins", ZoneAdminCommands.ServerLock));
        Register(new Command("reboot", PermissionLevel.Admin,
            "/reboot <seconds> <message>  — announce a shutdown", ZoneAdminCommands.Reboot,
            KeepCase: true));
        Register(new Command("rebootcancel", PermissionLevel.Admin,
            "/rebootcancel", ZoneAdminCommands.RebootCancel, KeepCase: true));
        Register(new Command("reloadconfig", PermissionLevel.Admin,
            "/reloadconfig  — what is live and what needs a restart",
            ZoneAdminCommands.ReloadConfig));
        Register(new Command("setmaxpacketloss", PermissionLevel.Admin,
            "/setmaxpacketloss <n>  — no such knob here",
            ZoneAdminCommands.SetMaxPacketLoss));
        Register(new Command("lighting", PermissionLevel.Admin,
            "/lighting <file>  — the lighting file is frozen", ZoneAdminCommands.Lighting));
        Register(new Command("dev", PermissionLevel.Dev,
            "/dev  — this server's dev tools are command-line flags", ZoneAdminCommands.Dev));

        // ---- people ------------------------------------------------------------------------------------
        Register(new Command("listinfo", PermissionLevel.Moderator,
            "/listinfo <name>  — everything known about one session",
            ZoneAdminCommands.ListInfo));
        Register(new Command("listpermissions", PermissionLevel.Moderator,
            "/listpermissions  — who has which permission level",
            ZoneAdminCommands.ListPermissions));
        Register(new Command("getnetstats", PermissionLevel.Moderator,
            "/getnetstats <name>", ZoneAdminCommands.GetNetStats));
        Register(new Command("findlog", PermissionLevel.Moderator,
            "/findlog <text>  — search the client's uploaded diagnostics",
            ZoneAdminCommands.FindLog));
        Register(new Command("listprocesses", PermissionLevel.Moderator,
            "/listprocesses [name]  — the client's own ClientProc.log",
            (s, a) => ZoneAdminCommands.ListClientLog(s, a, "ClientProc.log")));
        Register(new Command("listmodules", PermissionLevel.Moderator,
            "/listmodules [name]  — the client's uploaded module list",
            (s, a) => ZoneAdminCommands.ListClientLog(s, a, "ClientModules.log")));
        Register(new Command("listwindows", PermissionLevel.Moderator,
            "/listwindows [name]  — the client's uploaded window list",
            (s, a) => ZoneAdminCommands.ListClientLog(s, a, "ClientWindows.log")));
        Register(new Command("ban", PermissionLevel.Moderator,
            "/ban <name> [minutes] [reason]", ZoneAdminCommands.Ban));
        Register(new Command("banid", PermissionLevel.Moderator,
            "/banid <characterId> [minutes] [reason]", ZoneAdminCommands.BanId));
        Register(new Command("unban", PermissionLevel.Moderator,
            "/unban <name>", ZoneAdminCommands.Unban));
        Register(new Command("unbanid", PermissionLevel.Moderator,
            "/unbanid <characterId>", ZoneAdminCommands.UnbanId));

        // ---- the reference names this server answers with a REASON, not behaviour ----------------
        // One table, one sentence each (ZoneAdminCommands.Unimplemented). Registering them is the
        // point: an unregistered name is invisible to the client and typing it produces silence.
        foreach ((string name, PermissionLevel level, string why) in ZoneAdminCommands.Unimplemented)
        {
            string reason = why;
            Register(new Command(name, level, $"/{name}  — NOT IMPLEMENTED: {why}",
                (s, a) =>
                {
                    _ = a;
                    return ZoneAdminCommands.NotImplemented(s, name, reason);
                }));
        }

        // /help LAST so it can list everything above it. It is also the catch-all: an unknown
        // name reaches the server as flhash("HELP") with empty args (findings.md:6681).
        Register(new Command("help", PermissionLevel.Default,
            "/help [page|command]  — the paginated command list", ZoneAdmin.Help));

        return registry;
    }

    private static string[] BuildNames()
    {
        // Touching Registry forces BuildRegistry to run and fill Ordered. Both are static
        // initialisers in the same class, so the order between them is not guaranteed by field
        // order alone — reading Registry here makes it explicit.
        _ = Registry.Count;
        return [.. Ordered.Select(command => command.Name)];
    }

    /// <summary>Does the registry answer this hash? Used by the boot self-check to prove
    /// <c>flhash("HELP")</c> — the value an unknown command arrives as — has a handler.</summary>
    internal static bool Handles(uint commandHash) => Registry.ContainsKey(commandHash);

    /// <summary>One usage line for a named command, or null.</summary>
    internal static string? Describe(string name)
    {
        foreach (Command command in Ordered)
        {
            if (string.Equals(command.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return $"{command.Usage}   [{command.PermissionLevel}]";
            }
        }

        return null;
    }

    /// <summary>
    /// ROUND 25 — the names this permission level may run, sorted, for the paginated
    /// <c>/help</c>. The reference filters by permission the same way
    /// (<c>commandhandler.ts:110-114</c>) and sorts before paginating, which is why its own reply
    /// in the oracle session starts at <c>/!!h1custom!!</c> and runs alphabetically.
    /// </summary>
    internal static string[] NamesFor(PermissionLevel level)
    {
        var names = new List<string>(Ordered.Count);

        foreach (Command command in Ordered)
        {
            if (command.PermissionLevel <= level)
            {
                names.Add(command.Name);
            }
        }

        names.Sort(StringComparer.OrdinalIgnoreCase);
        return [.. names];
    }

    /// <summary>The <c>/help</c> body: everything this permission level may run, then a tail
    /// naming what it may not, so a non-admin can see that admin commands exist.</summary>
    internal static IEnumerable<string> HelpLines(PermissionLevel level)
    {
        var locked = new List<string>();

        foreach (Command command in Ordered)
        {
            if (command.PermissionLevel <= level)
            {
                yield return command.Usage;
            }
            else
            {
                locked.Add(command.Name);
            }
        }

        if (locked.Count > 0)
        {
            yield return $"needs a higher permission level: {string.Join(", ", locked)}";
        }
    }

    /// <summary>An offline session for <c>--selftest-console</c>. Same construction the match and
    /// combat self-tests use.</summary>
    internal static ZoneSession SelfTestSession(PermissionLevel level)
    {
        var soe = new SoeSession(
            new IPEndPoint(IPAddress.Loopback, 45000 + (int)level),
            sessionId: 45000u + (uint)level,
            protocolName: "ExternalGatewayApi_3",
            SessionParameters.Default,
            useEncryption: false);

        var session = new ZoneSession(
            soe,
            new PlayerCharacter
            {
                CharacterId = 0xC0FFEE0000000000ul + (ulong)level,
                Name = $"ConsoleTest{(int)level}",
            })
        {
            PermissionLevel = level,
        };

        session.Match.Reset();
        return session;
    }

    /// <summary>
    /// Handles <c>Command.ExecuteCommand</c> (<c>0x09 0x0042</c>). <paramref name="inner"/> is the
    /// whole base-<c>0x09</c> payload including the three opcode bytes; the body starts at
    /// <c>inner[3]</c>. Returns the packets to send the client (empty on a miss, a truncated body,
    /// or a denied permission).
    /// </summary>
    public static List<byte[]> ExecuteCommand(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        // 3 opcode bytes + u32 commandHash + u32 argument-length. Anything shorter is not a
        // well-formed ExecuteCommand; drop it rather than read past the end.
        const int HeaderLength = 3 + sizeof(uint) + sizeof(uint);
        if (inner.Length < HeaderLength)
        {
            Console.WriteLine(
                $"[zone] {session.Remote}    ExecuteCommand too short — {inner.Length} bytes");
            return [];
        }

        uint commandHash = BitConverter.ToUInt32(inner[3..7]);
        uint argLength = BitConverter.ToUInt32(inner[7..11]);

        string arguments = string.Empty;
        if (argLength > 0)
        {
            long end = 11L + argLength;
            if (end > inner.Length)
            {
                Console.WriteLine(
                    $"[zone] {session.Remote}    ExecuteCommand arguments length {argLength} runs "
                        + $"past the {inner.Length}-byte payload — dropped");
                return [];
            }

            arguments = Encoding.UTF8.GetString(inner[11..(int)end]);
        }

        if (!Registry.TryGetValue(commandHash, out Command? command))
        {
            // A hash we do not answer is nearly always a name the client DOES know (one of the
            // reference implementation 172 that this server has not implemented). Say so on screen — silence here
            // is what "the console is broken" feels like.
            Console.WriteLine(
                $"[ADMIN] {session.Remote} ExecuteCommand hash=0x{commandHash:x8} "
                    + $"args=\"{arguments}\" — NO HANDLER. If this was a name you typed, it is one "
                    + "of the reference's 172 that this server does not implement; /help lists "
                    + "what it does.");

            return ZoneAdmin.Say("that command is not implemented on this server — try /help");
        }

        // Reference arg split (commandhandler.ts:79-85): whitespace on the lowercased string,
        // unless the command sets keepCase — the six that carry human text do.
        string[] args = arguments.Length == 0
            ? []
            : (command.KeepCase ? arguments : arguments.ToLowerInvariant())
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (command.PermissionLevel > session.PermissionLevel)
        {
            return ZoneAdmin.Deny(session, command.Name, command.PermissionLevel);
        }

        Console.WriteLine(
            $"[ADMIN] {session.Remote} /{command.Name} args=[{string.Join(' ', args)}] "
                + $"({session.PermissionLevel})");

        ZoneAdmin.CountExecution();

        // ROUND 27 - ONE LINE, ONE CHANNEL, ONCE. See ZoneAdmin.OneChannel: any TextAlert a
        // handler built becomes the same text on Chat.ChatText, and a line the reply would have
        // sent twice is dropped. This is the dispatcher because it is the only place that sees
        // every command's finished reply, including the handlers in files this round does not own.
        List<byte[]> answer = ZoneAdmin.OneChannel(command.Execute(session, args));

        // ROUND 27 — NO COMMAND ANSWERS WITH SILENCE. Found by this round's own self-test the
        // moment it started driving the whole curated set instead of only the reference's names:
        // /speed, /hurt and /combat each wrote a full report to the SERVER console and returned
        // no packets, so from inside the game they were indistinguishable from a dead console —
        // which is exactly the complaint that started the console work in round 22. Their bodies
        // live in files this round does not own (ZoneSpeed.cs, ZoneCombat.cs), and the fix
        // belongs here anyway: the dispatcher is the one place that knows a handler produced
        // nothing. The player gets the command's own usage line, which also tells them the form
        // that would have produced output.
        if (answer.Count == 0)
        {
            Console.WriteLine(
                $"[ADMIN] {session.Remote} /{command.Name} returned no packets — answering with "
                    + "its usage line so the console is never silent");

            return ZoneAdmin.Say(
                $"/{command.Name} ran; its report went to the server log.  {command.Usage}");
        }

        return answer;
    }

    /// <summary>
    /// h1emu's <c>flhash</c> (<c>utils/utils.ts:1321-1333</c>), ported with JS integer semantics
    /// preserved: bitwise operands are ToInt32-coerced, the two multiplies are kept in a
    /// wide integer so they are NOT truncated before the shift/xor, and the final value is the low
    /// 32 bits of <c>32769 * inner</c> exactly as <c>hash.toString(16).slice(-8)</c> yields.
    /// </summary>
    internal static uint Flhash(string value)
    {
        int hashvar2 = 0;

        foreach (char c in value)
        {
            // hashvar1 = hashvar2 + charCode  — a plain JS number, NOT re-coerced to int32 before
            // the multiply, so it is held wide.
            long hashvar1 = (long)hashvar2 + c;
            long product = 1025L * hashvar1;
            int p = unchecked((int)product); // ToInt32 of (1025 * hashvar1)
            hashvar2 = unchecked((p >> 6) ^ p); // >> is JS sign-propagating shift == C# int >>
        }

        long q = 9L * hashvar2;
        int qi = unchecked((int)q); // ToInt32 of (9 * hashvar2)
        int inner = unchecked((qi >> 11) ^ qi);
        long hash = 32769L * inner; // wide; may be negative

        // Number("0x" + hash.toString(16).slice(-8)) — the low 8 hex digits, i.e. hash mod 2^32.
        // (For real command names |hash| has >8 hex digits, so any leading '-' is sliced away.)
        return unchecked((uint)hash);
    }

    // ---- commands -----------------------------------------------------------------------------

    /// <summary>
    /// <c>/tp &lt;x&gt; &lt;y&gt; &lt;z&gt;</c> (MODERATOR) — repositions the player. Mirrors the
    /// reference (<c>commands.ts:1355</c>): an axis given as <c>~</c> or a non-number keeps the
    /// current value, and the loading screen is raised only when the jump exceeds a 250-unit
    /// radius. The reposition is delivered by <c>ClientUpdate.UpdateLocation</c> (<c>0x11 0x000a</c>),
    /// the same packet the world transfer uses to place the character.
    /// </summary>
    private static List<byte[]> Teleport(ZoneSession session, string[] args)
    {
        // r22-loot-reachability, ONE LINE: /tp <name> — a named destination (drop, spawn,
        // loot1..loot12). The three-number form below is untouched. See ZoneDropPoint.
        if (args.Length == 1)
        {
            return ZoneDropPoint.TeleportCommand(session, args);
        }

        if (args.Length < 3)
        {
            return ZoneAdmin.Say(
                "usage: /tp <x> <y> <z>   (~ keeps an axis; /where prints one)"
                    + "   or /tp <name>   (drop, spawn, loot1..; /loot lists them)");
        }

        float curX = session.HasPlayerPosition ? session.PlayerX : 0f;
        float curY = session.HasPlayerPosition ? session.PlayerY : 0f;
        float curZ = session.HasPlayerPosition ? session.PlayerZ : 0f;

        float x = Axis(args[0], curX);
        float y = Axis(args[1], curY);
        float z = Axis(args[2], curZ);

        // triggerLoadingScreen = !isPosInRadius(250, current, target) — 3D distance, matching the
        // reference. Without a known current position, do not force a loading screen.
        bool triggerLoadingScreen = false;
        if (session.HasPlayerPosition)
        {
            float dx = x - curX;
            float dy = y - curY;
            float dz = z - curZ;
            triggerLoadingScreen = (dx * dx) + (dy * dy) + (dz * dz) > 250f * 250f;
        }

        // Track the new position so subsequent range checks measure from where the player now is;
        // the client will confirm with its own position updates shortly.
        session.PlayerX = x;
        session.PlayerY = y;
        session.PlayerZ = z;
        session.HasPlayerPosition = true;

        Console.WriteLine(
            $"[ADMIN] {session.Remote} /tp -> ({x:0.##}, {y:0.##}, {z:0.##}) "
                + $"loadingScreen={triggerLoadingScreen}");

        List<byte[]> packets = [UpdateLocation(x, y, z, triggerLoadingScreen)];
        packets.AddRange(
            ZoneAdmin.Say($"teleported to ({x:0.##}, {y:0.##}, {z:0.##})"));

        return packets;
    }

    /// <summary>
    /// <b>ROUND 29 OFF-SWITCH.</b> True (default): <c>/give</c> hands over a weapon with an empty
    /// magazine, which is what the reference implementation's <c>/give</c> does unconditionally — the reference's
    /// <c>generateItem</c> builds <c>new Weapon(item)</c> and that constructor defaults
    /// <c>ammoCount</c> to 0 (<c>classes/weapon.ts:38</c>), for every caller, in every world.
    /// False lets <c>/give</c> fall through to whatever the magazine fallback says, which is what
    /// this command did before (a full clip under <c>StartWeaponsLoaded</c>).
    ///
    /// <para>
    /// Kept separate from <c>ZoneCombat.ParityGunsSpawnEmpty</c> on purpose: that switch is about
    /// the LOOT MODEL and is scoped to the parity world, this one is about a debug verb and holds
    /// regardless, exactly as the reference's does.
    /// </para>
    /// </summary>
    internal static readonly bool GiveMatchesCapturedGenerateItem = true;

    /// <summary>
    /// <c>/give &lt;itemDefinitionId&gt; [count]</c> (ADMIN) — grants an item exactly as picking it
    /// off the ground does, through <see cref="ZoneInventory.TryGrant"/>.
    ///
    /// <para>
    /// It exists to make the inventory testable without hunting the world for a specific spawn:
    /// <c>/give 68</c> is the one-line click-test for the loadout fork (an M16A4 in the hands), and
    /// <c>/give 1353</c> for the container fork. Because it goes through the SAME grant, a bug it
    /// reproduces is a bug the pickup path has.
    /// </para>
    /// </summary>
    private static List<byte[]> Give(ZoneSession session, string[] args)
    {
        if (args.Length < 1 || !uint.TryParse(args[0], out uint itemDefinitionId))
        {
            return ZoneAdmin.Say(
                "usage: /give <itemDefinitionId> [count]   e.g. /give 2088 (AR-15), /give 68");
        }

        int count = args.Length >= 2 && int.TryParse(args[1], out int parsed) ? parsed : 1;

        // ================================================================================
        //
        //  ROUND 29 (r29-guns-reload) — WHAT the reference's /give ACTUALLY DOES.
        //
        //  handlers/commands/commands.ts:3155:
        //      const item = server.generateItem(itemDefId, count, true);   // forceMaxDurability
        //      ...
        //      client.character.lootItem(server, item);                    // the loadout fork
        //
        //  and generateItem ends with `if (isWeapon) itemData.weapon = new Weapon(itemData)`,
        //  whose constructor is `this.ammoCount = ammoCount || 0` (classes/weapon.ts:38). No call
        //  site in the reference's tree passes the optional second argument for /give or for a ground spawn.
        //  So an admin-given gun on the reference server is EMPTY, unconditionally — it is not a property of
        //  the reference's loot model, it is a property of how every item he makes is made. Three further
        //  facts, recorded rather than copied:
        //    * `true` is forceMaxDurability: the reference's /give skips the random wear-off that ground and
        //      loot-table weapons get. This server does not model weapon durability at all, so
        //      there is nothing to match.
        //    * the reference's /give resolves an item NAME as well as an id, and takes a third argument to
        //      give to another player. Ours takes an id only; that is a tooling gap, not a
        //      behaviour difference, and it is in the report rather than implemented here.
        //    * the reference's /give does NOT bundle ammunition. The command that does is the reference's devconsole
        //      `weapon` (classes/devconsole.ts:368) — gun + 60 rounds — which is a different verb.
        //
        // ================================================================================
        int magazine =
            GiveMatchesCapturedGenerateItem && ZoneInventory.IsWeapon(itemDefinitionId) ? 0 : -1;

        bool granted = ZoneInventory.TryGrant(
            session, itemDefinitionId, count, out List<byte[]> packets, groundMagazine: magazine);

        string magazineNote = magazine < 0
            ? string.Empty
            : " with an EMPTY magazine (the reference's generateItem: new Weapon(item) -> ammoCount 0)";

        Console.WriteLine(
            $"[ADMIN] {session.Remote} /give {itemDefinitionId} x{count} -> "
                + $"{(granted ? "granted" : "REFUSED")}{magazineNote} ({packets.Count} packet(s))");

        packets.AddRange(
            ZoneAdmin.Say(
                granted
                    ? $"gave you item {itemDefinitionId} x{count}{magazineNote}"
                    : $"could not give item {itemDefinitionId} — no space, or no definition"));

        return packets;
    }

    /// <summary>
    /// <c>/drop &lt;itemGuid-hex | index&gt;</c> (ADMIN) — removes one carried item, through
    /// <see cref="ZoneInventory.TryRemove"/>.
    ///
    /// <para>
    /// <b>This is a test lever, not the game's drop.</b> The real drop is a c2s request the client
    /// sends from the inventory window, and the capture contains NO c2s inventory packet at all
    /// (the recorded session never opened the window), so its layout is unknown and nothing here
    /// guesses at it. What this exercises is the SERVER half — ItemDelete plus the right view
    /// refresh — which is the part that is byte-proven.
    /// </para>
    /// <para>
    /// The argument is either a 16-digit hex guid or a small decimal index into the carried list as
    /// <c>[LOOT]</c> prints it, because typing a 64-bit guid into a game console is its own bug
    /// source. Note the dispatcher lower-cases arguments, so hex must be given in lower case (it
    /// is parsed case-insensitively anyway).
    /// </para>
    /// </summary>
    /// <summary>
    /// ROUND 38 (r38-dragdrop) — <c>/dropstack</c>. The shared bot's <c>ItemsRequestUseItem</c>
    /// writer mirrors its count into BOTH <c>itemCount</c> and <c>intParamsA</c>, which is not the
    /// client's shape (<c>itemCount</c> is a constant 1 in <c>FUN_1405b43e0</c>; the tile's count
    /// rides in paramId 1). This command builds the client's exact 75 bytes for a carried stack —
    /// click-5 server.log L9175 with the guid and count swapped in — and pushes them through
    /// <see cref="ZoneItemUse.Handle"/>, so a bot burst (<c>--command "/give 1998 30" --command
    /// "/dropstack 1998"</c>) exercises the real reader and the real drop chain without touching
    /// tooling outside this worktree. It is a TEST path; players never type it.
    /// </summary>
    private static List<byte[]> DropStack(ZoneSession session, string[] args)
    {
        List<InventoryItem> carried = [.. ZoneInventory.AllItems(session)];

        if (args.Length < 1 || !uint.TryParse(args[0], out uint key))
        {
            return ZoneAdmin.Say(
                $"usage: /dropstack <itemDefinitionId|index> — {carried.Count} carried",
                carried.Select((item, i) => $"[{i}] item {item.ItemDefinitionId} x{item.Count} 0x{item.Guid:x16}"));
        }

        InventoryItem? target = carried.FirstOrDefault(i => i.ItemDefinitionId == key)
            ?? (key < carried.Count ? carried[(int)key] : null);

        if (target is null)
        {
            return ZoneAdmin.Say($"/dropstack {key} — not carried");
        }

        ulong self = session.Character.CharacterId;
        var packet = new byte[75];
        packet[0] = 0xad;
        packet[1] = 0x2b;
        BitConverter.TryWriteBytes(packet.AsSpan()[2..], 1u);               // itemCount — const 1
        BitConverter.TryWriteBytes(packet.AsSpan()[10..], 4u);              // option 4 DropItem
        BitConverter.TryWriteBytes(packet.AsSpan()[14..], self);
        BitConverter.TryWriteBytes(packet.AsSpan()[22..], self);
        BitConverter.TryWriteBytes(packet.AsSpan()[30..], self);
        BitConverter.TryWriteBytes(packet.AsSpan()[38..], target.Guid);
        packet[46] = 0;                                                     // noParams = 0
        BitConverter.TryWriteBytes(packet.AsSpan()[47..], 1u);              // intParamsA: 1 entry
        BitConverter.TryWriteBytes(packet.AsSpan()[51..], 1u);              //   paramId 1
        BitConverter.TryWriteBytes(packet.AsSpan()[55..], (uint)target.Count); // the tile's count

        Console.WriteLine(
            $"[LOOT] {session.Remote}    /dropstack — replaying the client's 75 B Drop for item "
                + $"{target.ItemDefinitionId} x{target.Count} guid=0x{target.Guid:x16}: "
                + Convert.ToHexString(packet).ToLowerInvariant());

        List<byte[]> burst = ZoneItemUse.Handle(session, packet);
        burst.AddRange(ZoneAdmin.Say(
            burst.Count > 0
                ? $"/dropstack: dropped item {target.ItemDefinitionId} x{target.Count}"
                : $"/dropstack: nothing happened for 0x{target.Guid:x16}"));

        return burst;
    }

    private static List<byte[]> Drop(ZoneSession session, string[] args)
    {
        List<InventoryItem> carried = [.. ZoneInventory.AllItems(session)];

        if (carried.Count == 0)
        {
            return ZoneAdmin.Say("/drop — you are carrying nothing");
        }

        if (args.Length < 1)
        {
            return ZoneAdmin.Say(
                $"usage: /drop <guid|index|hand> — {carried.Count} carried",
                carried.Select((item, i) => $"[{i}] item {item.ItemDefinitionId} 0x{item.Guid:x16}"));
        }

        // ROUND 35 (r35-dropanim) — `/drop hand`. The defect this round fixes only exists for the
        // item that is IN THE HAND, and nothing scriptable could name that item: a guid is
        // unknowable ahead of time and the index depends on dictionary order. One word makes the
        // bot rig able to reproduce it (`--command "/give 10" --command "/drop hand"`).
        if (args[0].Equals("hand", StringComparison.OrdinalIgnoreCase))
        {
            if (session.CurrentLoadoutSlot == ZoneLoadout.FistsLoadoutSlot
                || !session.Loadout.TryGetValue(session.CurrentLoadoutSlot, out InventoryItem? held))
            {
                return ZoneAdmin.Say(
                    $"/drop hand — nothing drawn (currentLoadoutSlot {session.CurrentLoadoutSlot}, "
                        + $"FISTS is {ZoneLoadout.FistsLoadoutSlot})");
            }

            List<byte[]> handBurst = ZoneLoot.Drop(session, held.Guid, 1);

            handBurst.AddRange(ZoneAdmin.Say(
                $"dropped the item in your hand: {held.ItemDefinitionId} 0x{held.Guid:x16} out of "
                    + $"loadout slot {session.CurrentLoadoutSlot}"));

            return handBurst;
        }

        string argument = args[0].StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? args[0][2..]
            : args[0];

        ulong guid;
        if (ulong.TryParse(
                argument,
                System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture,
                out ulong parsedGuid)
            && argument.Length > 4)
        {
            guid = parsedGuid;
        }
        else if (int.TryParse(argument, out int index) && index >= 0 && index < carried.Count)
        {
            guid = carried[index].Guid;
        }
        else
        {
            return ZoneAdmin.Say(
                $"/drop \"{args[0]}\" is neither a guid nor an index in 0..{carried.Count - 1}");
        }

        // ROUND 35 — THIS COMMAND USED TO BYPASS THE DROP. `TryRemove` deletes the item from the
        // server's model and sends ItemDelete + SetLoadoutSlots and nothing else: no ability
        // manager, no 95 03, no world entity, no fists. So every `/drop` test since round 21 was
        // exercising a path no player can reach, and the real chain (ZoneLoot.Drop, which round 33
        // rebuilt from the reference implementation's capture and round 35 finished) was never on it. Off-switch
        // AdminDropUsesRealChain restores the bypass.
#pragma warning disable CS0162 // const off-switch
        if (!AdminDropUsesRealChain)
        {
            bool removedOnly = ZoneInventory.TryRemove(session, guid, out List<byte[]> bypass);
            bypass.AddRange(
                ZoneAdmin.Say(removedOnly ? $"dropped 0x{guid:x16}" : $"could not drop 0x{guid:x16}"));

            return bypass;
        }
#pragma warning restore CS0162

        List<byte[]> packets = ZoneLoot.Drop(session, guid, 1);
        packets.AddRange(
            ZoneAdmin.Say(
                packets.Count > 0 ? $"dropped 0x{guid:x16}" : $"could not drop 0x{guid:x16}"));

        return packets;
    }

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 35 (default ON).</b> True: <c>/drop</c> goes through
    /// <see cref="ZoneLoot.Drop"/>, the same code the client's right-click DROP reaches, so what an
    /// admin or the bot rig tests is what a player gets. False: rounds 21-34, where it called
    /// <c>ZoneInventory.TryRemove</c> directly and the item simply vanished.
    /// </summary>
    internal const bool AdminDropUsesRealChain = true;

    /// <summary>
    /// <c>/spawncar [type]</c> (ADMIN) — puts a driveable vehicle at the player's feet.
    ///
    /// <para>
    /// Types: <c>offroader</c> (default), <c>pickup</c>, <c>policecar</c>, <c>atv</c>,
    /// <c>parachute</c>; the numeric <c>VehicleIds</c> value works too. The burst is the same one
    /// the world streamer sends for a placed car — <c>AddLightweightVehicle</c> then
    /// <c>LightweightToFullVehicle</c> — plus registration in the caller's spawned set so the
    /// interaction prompt and the mount fan-out can both find it.
    /// </para>
    /// <para>
    /// <b>This is the testing lever for the whole wave.</b> The 37 placed cars are scattered
    /// across Z2 and the Solo spawn is not next to one; without this, proving F-to-enter means
    /// walking. Spawning a <c>parachute</c> also exercises the match drop path by hand, without
    /// waiting out a countdown.
    /// </para>
    /// </summary>
    internal static List<byte[]> SpawnCarCommand(ZoneSession session, string[] args)
    {
        string requested = args.Length > 0 ? args[0] : "offroader";
        uint vehicleId = ZoneVehicleRegistry.VehicleIdForName(requested);

        if (vehicleId == 0)
        {
            return ZoneAdmin.Say(
                $"/spawncar \"{requested}\" — unknown. Try: offroader, pickup, policecar, atv, "
                    + "parachute");
        }

        // Three units in front is close enough to walk to and far enough not to spawn inside the
        // player, which on 1087 wedges the character in the vehicle's collision hull.
        float x = session.HasPlayerPosition ? session.PlayerX + 3f : 0f;
        float y = session.HasPlayerPosition ? session.PlayerY : 0f;
        float z = session.HasPlayerPosition ? session.PlayerZ : 0f;

        VehicleInstance vehicle = ZoneVehicleRegistry.Spawn(vehicleId, x, y, z);
        session.SpawnedEntities.Add(vehicle.CharacterId);

        Console.WriteLine(
            $"[zone] {session.Remote}    /spawncar {vehicle.Name} (id {vehicleId}, model "
                + $"{vehicle.ModelId}) guid=0x{vehicle.CharacterId:x16} transient={vehicle.TransientId} "
                + $"at ({x:0.00}, {y:0.00}, {z:0.00}), {vehicle.SeatCount} seat(s)");

        List<byte[]> packets =
        [
            ZoneVehicles.Lightweight(vehicle),
            ZoneFullEntity.FullVehicle(vehicle.TransientId, vehicle.CharacterId),
        ];

        packets.AddRange(ZoneAdmin.Say($"spawned a {vehicle.Name} three units in front of you"));

        return packets;
    }

    /// <summary>A <c>~</c> or non-numeric argument keeps <paramref name="current"/>, per the
    /// reference's <c>args[n] == "~" ? pos[n] : isNaN(Number) ? pos[n] : Number</c>.</summary>
    private static float Axis(string arg, float current) =>
        arg == "~" || !float.TryParse(
            arg, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out float value)
            ? current
            : value;

    /// <summary>
    /// <c>ClientUpdate_UpdateLocation</c> (<c>0x11 0x000a</c>) — the same layout
    /// <c>ZoneWorldTransfer.UpdateLocation</c> and <c>ZoneStaticView.SubjectMark</c> write: sub-id
    /// little-endian (<c>11 0a 00</c>), a vec4 position, a vec4 identity rotation, then
    /// <c>trigger_loading_screen</c> / <c>unk_u8_1</c> / <c>unk_bool</c>.
    /// </summary>
    internal static byte[] UpdateLocation(float x, float y, float z, bool triggerLoadingScreen)
    {
        var w = new PacketWriter(48);
        w.WriteUInt8(0x11);
        w.WriteUInt8(0x0a);
        w.WriteUInt8(0x00);

        w.WriteVector4(x, y, z, 1f);      // position
        w.WriteVector4(0f, 0f, 0f, 1f);   // rotation — identity
        w.WriteBool(triggerLoadingScreen);
        w.WriteUInt8(0);                  // unk_u8_1
        w.WriteBool(false);              // unk_bool

        return w.ToArray();
    }
}
