using LoginServer.Data;
using LoginServer.Compatibility;
using LoginServer.Login;
using LoginServer.Soe;
using LoginServer.Zone;

// A real server boot gets fresh match entropy. Byte-frozen dumps and self-tests retain their
// historical deterministic seeds. This must run before ZoneDropPoint / ZoneMatch initialize.
ZoneRuntime.Configure(args);

// 2026-09-01: a live server run gets a wall-clock prefix on every console line, so its log can
// be aligned with the client's own timestamped logs. Tool modes (--dump-*, --selftest-*, ...)
// keep bare lines because their transcripts are diffed. H1Z1_LOG_TIMESTAMPS=0 turns it off.
if (args.Length == 0
    && Environment.GetEnvironmentVariable("H1Z1_LOG_TIMESTAMPS") != "0")
{
    LoginServer.TimestampedConsole.Install();
}

CompatibilitySnapshot compatibility;
try
{
    compatibility = CompatibilityBootstrap.LoadAndVerify(AppContext.BaseDirectory);
}
catch (Exception exception)
{
    Console.Error.WriteLine($"[COMPAT] FATAL — {exception.Message}");
    Environment.ExitCode = 2;
    return;
}

// The dump commands are byte-frozen instruments whose console output is diffed as well as their
// files. Validate their contract, but do not add the build banner to those archived transcripts.
bool isFrozenDump = args.Length > 0
    && args[0].StartsWith("--dump-", StringComparison.Ordinal);

if (!isFrozenDump)
{
    compatibility.PrintSummary();
}

if (args is ["--compatibility-report"])
{
    compatibility.PrintDetailedReport();
    return;
}

if (args is ["--verify-target", string clientRoot])
{
    Environment.ExitCode = compatibility.VerifyClient(clientRoot, Console.Out) ? 0 : 2;
    return;
}

using var shutdown = new CancellationTokenSource();

Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    shutdown.Cancel();
};

string blobPath = Path.Combine(AppContext.BaseDirectory, "Data", "loginReply.bin");
byte[] loginReplyBlob = File.ReadAllBytes(blobPath);
Console.WriteLine($"[login] loaded captured LoginReply: {loginReplyBlob.Length} bytes");

// Up front, so a malformed data file fails the launch instead of the first login.
ZoneItemDefinitions.Load(Path.Combine(AppContext.BaseDirectory, "Data", "itemDefinitions.json"));

// The reference server's data tables, read in place. Loaded BEFORE the offline dump flags below
// so `--dump-onlogin` prints the same [DATA] census as a real boot — that is the only way to read
// the census on a machine where the ports are already taken by a running server.
//
// Unlike the line above this one cannot fail the launch: the tree is optional, and a machine with
// no TS checkout must still boot on the built-in data. Nothing on the wire reads these yet.
GameData.LoadAll();

// The Z2 world itself: ground loot, doors and vehicles placed from the tables above. Prints a
// [WORLD] census and, for the loot, the full derivation from 166,158 placed spawner positions
// down to the items that actually exist. Cheap and non-fatal — an empty world is a diagnosable
// state, a failed launch is not.
ZoneWorldObjects.Build();

// ROUND-22 LOOT-SYSTEM HOOK (one line + this comment). Anchors the loot despawn clock to the
// moment the world was built, prints the loaded loot tables' feature census and the reach census
// (how much loot a player can actually walk to from the spawn point) and names every timer the
// respawn/despawn model runs on. See ZoneLootSpawner.
ZoneLootSpawner.SelfCheck();

// ROUND-22 LOOT-REACHABILITY HOOK (one line + this comment). Prints where the match drop will
// actually put the roster, how much loot is under it, the capture-derived rail heading and every
// place /loot and /tp <name> can send you. See ZoneDropPoint.
ZoneDropPoint.SelfCheck();

// Pack the ~1.18 MB DynamicAppearance table AT BOOT rather than on the first login. Two reasons,
// both about evidence: its [TABLE] lines (row counts, predicted vs written bytes, fragment count)
// then appear in the boot log where they can be read before a client is anywhere near the server,
// and its size self-check throws HERE — at launch, attributably — instead of half way through a
// login push. Same reason the TS server packs it in setupServer (packDynamicAppearance1087).
_ = ZoneDynamicAppearance.Build();

// The menu ghost's facing packet, packed and parsed straight back through the inbound movement
// reader. See ZoneMannequin.SelfCheck — this is the only offline check available on a packet
// whose failure mode is "the wardrobe double quietly faces the wrong way".
ZoneMannequin.SelfCheck();

// The remote-player spawn snapshot, same treatment — but checked with ParseExact, because this
// one's failure mode is a 0x1000 tail the client silently drops the whole packet over. See
// ZoneVisibility.SelfCheck.
ZoneVisibility.SelfCheck();

// r22 self-visibility, one line: the self-guard proves itself offline at every boot.
ZoneSelfGuard.SelfCheck();

// The clock every remote player is drawn against. Runs the CLIENT's own bias arithmetic over this
// server's own Synchronization reply and prints the latency a position update would come out as —
// the only offline check on a defect that produces no error, no drop and no malformed packet, just
// players that are built, dressed, placed and never drawn. See ZoneHeartbeat.SelfCheck.
ZoneHeartbeat.SelfCheck();

// The wardrobe catalogue, its census against the reference's published counts, and five REAL
// captured tile clicks replayed against it. See ZoneWardrobe.SelfCheck — a misrouted click is
// silent, so this is the only place it can be caught without a client.
ZoneWardrobe.SelfCheck();

// WAVE r21-speed. Prints every speed packet this server can send, as hex, with the u/s it should
// produce, and asserts the Command.RunSpeed writer against the seven bytes taken off the
// reference's wire. Speed is post-login, so no dump covers it and this is the only offline check
// there is. See ZoneSpeed.SelfCheck.
ZoneSpeed.SelfCheck();

// What the ITEM CATALOGUE says about those same skins — the half of the wardrobe that lives in
// CommandItemDefinitions and that no server log has ever shown. See
// ZoneItemDefinitions.WardrobeFieldProbe: "the wardrobe is empty" and "the wardrobe is full" are
// the same server log, and the 2026-08-20 regression hid in exactly that gap.
ZoneItemDefinitions.WardrobeFieldProbe();

// ZoneDynamicAppearance.TintSelfCheck (round 22): which wardrobe ids can be tinted AT ALL.
ZoneDynamicAppearance.TintSelfCheck();

// GenderModels.SelfCheck (round 22): resolve EVERY granted apparel id for BOTH genders and print
// the misses. A tile that resolves for a male body and not a female one is half the player base
// looking at a broken character, and until this line there was no way to know which tiles those
// were without clicking all of them twice. See --selftest-gender for the assertions.
GenderModels.SelfCheck();

// ROUND 23, character-render agent. Three boot proofs, none of which needs a client:
//   * the reference implementation's captured 683-byte 0x9501 and 151-byte 0x9502 are rebuilt from the reference's ITEM IDS
//     through THIS server's mesh ladder, tint tables and gender resolver, and compared byte for
//     byte - so the whole equipment path is checked against a wire that was rendering skins;
//   * the nine tiles the user clicked at 21:16 are replayed and their meshes printed, because
//     eight of them were being dressed in their CATEGORY prototype's mesh;
//   * the saved legs pick (item 2364) is printed with its mesh and shader group, because a tint
//     group on a NoTint mesh is exactly the untextured grey the user reported.
ZoneCharacterEquipment.CaptureSelfCheck();

// ROUND 24, equipment-resend agent. The census nobody had taken: round 22 measured tint coverage
// over the 539 WARDROBE-GRANTED ids and found 534 covered, and the first helmet the 18:05 player
// picked up off the GROUND (2170) was reported grey five times mid-match. It had two appearance
// rows all along and no auto-equip path ever asked for them. This walks the ground loot tables and
// names every wearable they can produce, with what its tint resolves to.
ZoneCharacterEquipment.GroundWearableTintCensus();

// ROUND 25, skins-oracle: what the CLIENT will resolve for every wearable id on both bodies -
// the row it picks, the mesh that row names and whether that row's shader group is untinted.
// One line at boot instead of one click-test per defect. See ZoneSkinCensus.
ZoneSkinCensus.Run();

// ROUND 24: which ids carry a texture alias for a mesh this server no longer sends. The user's
// saved legs (2364) went out for a whole session as the TINTABLE mesh with the NoTint mesh's baked
// alias, and the analyst's frames show flat grey legs and a raw-muscle body for it.
ZoneCharacterEquipment.OrphanedAliasCensus();

// ROUND 24: the change detector, replayed against the 18:05 session's own 50 equipment triggers.
// The one-line defect it exists to catch (LastSent written at BUILD time) produced 44 suppressions
// and 6 sends and could not be seen from any packet — only from the decision.
ZoneCharacterEquipment.ReplaySelfCheck();

// ROUND 23: the 40-byte escrow account-item row, against the reference implementation's first 0xad14 row.
ZoneAccountItems.EscrowSelfCheck();

// The reliable channel against a lossy link. Not part of a normal boot: it pushes ~2,500
// datagrams through a real ReliableInputStream and is the only check in this project that
// exercises the RETRANSMISSION path, which three separate loading-screen hangs have now come out
// of. See ReliableStreamSelfTest.
// ROUND 31 (r31-ticket). The mock web API as a STANDALONE process, so the login path can be
// click-tested against a web server that is guaranteed to be up before agent r31-web's real one
// exists. Same four internal endpoints, same X-H1Z1-Server-Key (from H1Z1_SERVER_KEY), loopback
// only, no database - it forgets everything when it stops.
//
//   H1Z1_SERVER_KEY=<key> dotnet run -- --mock-web 31280
//
// It is above every other early return because it binds a socket and returns nothing: nothing
// else in this file should run for it.
if (args is ["--mock-web"] or ["--mock-web", _])
{
    int mockPort = args.Length > 1 && int.TryParse(args[1], out int parsed) ? parsed : 31280;
    string mockKey = Environment.GetEnvironmentVariable("H1Z1_SERVER_KEY") ?? "dev-server-key";

    using var mock = new LoginServer.Account.MockWebApi(mockPort, mockKey);

    Console.WriteLine($"[mock-web] {mock.BaseUrl} — 4 internal endpoints, key \"{mockKey}\"");
    Console.WriteLine("[mock-web]   POST /api/internal/names/claim");
    Console.WriteLine("[mock-web]   POST /api/internal/match-results   (idempotent on matchId)");
    Console.WriteLine("[mock-web]   POST /api/internal/presence");
    Console.WriteLine("[mock-web]   GET  /api/internal/accounts/{accountId}");
    Console.WriteLine("[mock-web] Ctrl+C to stop. Nothing is persisted.");

    var mockIdle = new TaskCompletionSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; mockIdle.TrySetResult(); };
    await mockIdle.Task;

    Console.WriteLine(
        $"[mock-web] stopping — {mock.Requests} request(s), {mock.MatchesRecorded} match(es), "
            + $"{mock.Presence.Count} presence ping(s)");
    return;
}

if (args is ["--selftest-soe"])
{
    ReliableStreamSelfTest.Run();
    return;
}

// Round 21, accounts agent. Byte-asserts every login packet this wave added against the reference
// TS packers (tools	soracle\login\oracle.js) and exercises create / select / delete / reload
// against a throwaway save dir. Runs before anything binds a socket.
if (args is ["--selftest-accounts"])
{
    Environment.ExitCode = AccountSelfTest.Run();
    return;
}

// Round 22, gender-models agent. Offline, in-process, no socket: asserts the gender derivation
// (the reference's getGender), the <gender> substitution, the gender-baked swap, the
// missing-mesh fallback and the attachment-group invariant — an attachment resolved from the same
// actor model as the base body is always the same gender as that body. Ends with the boot census.
if (args is ["--selftest-gender"])
{
    Environment.ExitCode = GenderModels.SelfTest() ? 0 : 1;
    return;
}

// Round 22, dev-console agent. Offline proof of the whole typed-command path: the flhash the
// client sends, the AddWorldCommand set (every registered command must be in it or the client
// sends HELP instead), both reply channels against the reference implementation's captured bytes, the permission
// gate, locality, god mode and heal. Needs the account store for the admin sources, so it loads
// it first — a throwaway read, no writes. See ZoneAdmin.SelfTest.
if (args is ["--selftest-console"])
{
    AccountStore.Load();
    Environment.ExitCode = ZoneAdmin.SelfTest() ? 0 : 1;
    return;
}

// The legacy identity, and ONLY for the offline dumps below. Every real client gets its own
// character, minted by CharacterRoster and correlated login-to-zone by the id the client itself
// echoes — see LoginPacketHandler and ZonePacketHandler's gateway LoginRequest case.
//
// This one is constructed directly on purpose: the dumps have no client to mint for, and their
// output is diffed byte-for-byte against archived runs, so they must keep naming
// 0xf3021b3a10d46e8c / "Survivor" whatever the roster is doing.
var character = new PlayerCharacter();

if (args is ["--dump-onlogin", string dumpDirectory])
{
    int index = 0;
    foreach (byte[] zonePacket in ZoneOnLogin.Build(character))
    {
        string path = Path.Combine(dumpDirectory, $"onlogin_{index++}_0x{zonePacket[0]:x2}.bin");
        File.WriteAllBytes(path, zonePacket);
        Console.WriteLine($"[dump] {path} ({zonePacket.Length} bytes)");
    }

    // The wardrobe announce is no longer part of the login push — it goes at ClientIsReady and
    // again when the wardrobe window opens (see ZoneWardrobe.Announce). It is dumped here anyway,
    // because "what the server sends this client" is the thing worth byte-walking offline, and
    // these three packets are the ones the tile-lock investigation turns on.
    int wardrobeIndex = 0;
    foreach (byte[] zonePacket in ZoneWardrobe.Announce(null, "--dump-onlogin"))
    {
        string path = Path.Combine(
            dumpDirectory, $"wardrobe_{wardrobeIndex++}_0x{zonePacket[0]:x2}{zonePacket[1]:x2}.bin");
        File.WriteAllBytes(path, zonePacket);
        Console.WriteLine($"[dump] {path} ({zonePacket.Length} bytes)");
    }

    return;
}

// ROUND 22, gender-models agent — THE FEMALE DUMP VARIANT.
//
// --dump-onlogin is byte-frozen against a MALE character (`new PlayerCharacter()`, head type 1),
// so it cannot show what changed for a female one: it is byte-identical before and after this
// branch, which proves the male path did not regress and proves nothing else. This instrument
// builds the SAME login burst for head type 4 (FEMALE_WHITE, actor model 9474) and dumps it next
// to it, so the female bytes have a baseline of their own from now on.
//
// It is NOT one of the frozen instruments and is not in the md5 comparison of the seven: it is a
// new file set that did not exist before, and its whole purpose is to differ.
if (args is ["--dump-onlogin-female", string femaleDirectory])
{
    var femaleCharacter = new PlayerCharacter { HeadType = 4, Gender = 0 };

    Console.WriteLine(
        $"[dump] female variant: head type {femaleCharacter.HeadType}, actor model "
            + $"{femaleCharacter.Appearance.ActorModelId}, head actor \"{femaleCharacter.HeadActor}\", "
            + $"wire gender {femaleCharacter.Appearance.Gender}, model gender "
            + $"{femaleCharacter.ModelGender} ({GenderModels.NameOf(femaleCharacter.ModelGender)}) "
            + "— note the create packet said gender 0, which this server used to store as MALE");

    int femaleIndex = 0;
    foreach (byte[] zonePacket in ZoneOnLogin.Build(femaleCharacter))
    {
        string path = Path.Combine(
            femaleDirectory, $"onlogin_{femaleIndex++}_0x{zonePacket[0]:x2}.bin");
        File.WriteAllBytes(path, zonePacket);
        Console.WriteLine($"[dump] {path} ({zonePacket.Length} bytes)");
    }

    return;
}

// The same idea as --dump-onlogin, for the menu. Every viewpoint goes through the REAL inbound
// path — a synthesised StaticViewRequest, parsed by the same reader the client's packet hits — so
// the dump exercises the request side as well as the reply builder. Decoding the result against
// the schema's unpack case is the cheap way to catch a misplaced write: on the wire a bad field
// produces silence, not an error.
if (args is ["--dump-staticview", string staticViewDirectory])
{
    ZoneStaticView.Dump(staticViewDirectory);
    return;
}

// The same idea for the world: one real entity of each kind, taken from what the census above
// actually built, written out with its byte count. A mid-packet desync on 1087 is SILENT (law
// 10), so the size is the only thing a wire capture can be checked against — and these are the
// first entity packets in this server that carry non-default rotation, scale and useCollision.
if (args is ["--dump-world", string worldDirectory])
{
    ZoneWorldStream.Dump(worldDirectory);
    return;
}

// WAVE match. One of every match/gas packet, each with its expected byte count and the decompile
// that count comes from. The 0xcf family has NO row in the client's registration table and every
// one of its sub-handlers ends in an exact-consume check, so a one-byte error is answered with
// silence — this is where that gets caught, offline (law 10).
if (args is ["--dump-match", string matchDirectory])
{
    ZoneMatch.Dump(matchDirectory);
    return;
}

// ROUND 26 (r26-reference-loot-parity), ONE HOOK. Writes the world's ground loot in the EXACT JSON
// shape tools\refserver\loot-oracle.js writes for the reference implementation's TypeScript server, so one script
// (tools\refserver\loot-census.py) reads both and the diff is a diff rather than a translation.
// Set H1Z1_LOOT_SEED to take independent samples — the reference's draw is Math.random() and three of the reference's
// boots are three worlds, ours is seeded and would otherwise be the same world three times.
// It writes a JSON census, not a packet, so it does not belong with the byte-frozen dumps above.
if (args is ["--dump-world-loot", string lootDumpPath])
{
    ZoneLootParity.Dump(lootDumpPath, $"ours-seed{ZoneWorldObjects.LootSeed}");
    return;
}

// ROUND 35 (r35-loot). THE RENDERED PLACEMENT LISTING. The 19:53 recording could not name a floor
// item (small window, no [F] prompt in shot), so the artefact that shows what the ruling did to the
// floor is a plan view of the built clusters: every entity with its id, its stack, its ground model
// and its measured offset from the gun. Text, on purpose — it is meant to be diffed and pasted.
if (args is ["--dump-loot-clusters", string clusterDumpPath])
{
    string listing = ZoneLootClusters.Render(ZoneWorldObjects.LootSnapshot(), clusters: 12);

    Directory.CreateDirectory(
        Path.GetDirectoryName(Path.GetFullPath(clusterDumpPath)) ?? ".");
    File.WriteAllText(clusterDumpPath, listing);
    Console.WriteLine(listing);
    Console.WriteLine($"[KOTK-CLUSTER] listing written to {clusterDumpPath}");
    return;
}

// ROUND 33 (r33-items, item 8). The STAGING-COMPOUND census: every entity this server places
// within ZoneCompoundLoot.ParityRadius of the compound centre, next to the ten AddLightweightNpc
// the captured reference server sent in the same building. See Zone\ZoneCompoundLoot.cs.
if (args is ["--dump-compound-loot", string compoundDumpPath])
{
    ZoneCompoundLoot.Dump(compoundDumpPath);
    return;
}

// ROUND 21, INTEGRATION PASS. The one call that joins the eight merged subsystems to each other:
// the parachute into the match drop, combat's death path into the gas, the doors-loot inventory
// into combat's reloads, and the world-reset hooks (vehicles, doors, loot, accounts, combat) into
// the match reset. See Zone\ZoneIntegration.cs — every seam it fills prints one [WIRE] line.
//
// It sits ABOVE every self-check and every SELFTEST below on purpose. ZoneMatchFlow.SelfCheck
// reports whether the parachute hook is wired, and a self-check that runs before the wiring can
// only ever report the state the merge left behind; --selftest-match's own world-reset step
// printed "⚠ NOT reset: [loot, doors, vehicles]" for exactly that reason, which is a boot-order
// artefact and not a finding.
//
// It sits BELOW the byte-frozen --dump-onlogin / --dump-staticview / --dump-world / --dump-match
// early returns, which are diffed against archived runs. Wiring writes no packet — it assigns
// delegates and fills a hook list — so the three dumps that DO run after it (remoteplayer,
// inventory, vehicle) are unaffected, and dumpall.sh hashes only the .bin files anyway.
ZoneIntegration.Wire();

// WAVE r21-match-flow. --dump-match asks "are these bytes the right LENGTH". This asks the
// question no length check can answer: does the state machine actually get from Idle to Dropping,
// and do the packets leave in the ORDER the client needs them in (Unk17 before Unk16 before the
// label blank — the ordering round 7 spent a whole click-test discovering). Three synthetic
// sessions, a synthetic clock, no socket, every phase's datagrams printed as hex.
if (args is ["--selftest-match"])
{
    ZoneMatchFlow.SelfTest();
    return;
}

// THE ORACLE DIFF for the "remote players are invisible" investigation: the menu mannequin's
// AddLightweightPc — the only one of these this client has ever been proven to render — against
// the live remote player's, walked field by field with the client's own deserializer as the
// authority. See ZoneRemotePlayerDiff; it is where the round-2 mount hypothesis was refuted.
if (args is ["--dump-remoteplayer", string remotePlayerDirectory])
{
    ZoneRemotePlayerDiff.Dump(remotePlayerDirectory);
    return;
}

// WAVE inventory. Every inventory/equipment/loadout packet the pickup path can write, printed next
// to the SAME packet as the reference server put it on the wire (extracted from
// captures/game_clean.pcapng — see out/wave20260820/inventory_layouts.md). It is deliberately NOT
// one of the five byte-frozen instruments: it exercises post-login interactive paths, so its output
// is expected to change whenever those do.
if (args is ["--dump-inventory", string inventoryDirectory])
{
    ZoneInventoryProbe.Dump(inventoryDirectory);
    return;
}

// VEHICLES (wave r21). Every mount/vehicle writer, asserted byte-for-byte against the TS 1087
// packer run as an oracle (tools/tsoracle/vehicle-oracle.js). The 0x89 family has ZERO packets in
// the reference implementation's capture, so the reference implementation's own packer is the only authority there
// is — and consulting it means RUNNING it, not reading its schema. See ZoneVehicleProbe.
if (args is ["--dump-vehicle", string vehicleDirectory])
{
    ZoneVehicleProbe.Dump(vehicleDirectory);
    return;
}

// ...and the state machine, driven end to end with no socket: spawn, F to enter, a passenger, the
// lightweight->full rebuild that WIPES possession state, the AutoMount echo, a driven position
// relayed as 0x79, dismount, and the parachute. Prints the packet sequence with hex.
if (args is ["--selftest-vehicle"])
{
    ZoneVehicleProbe.SelfTest();
    return;
}

// COMBAT. The seven REAL captured Collision.Damage reports, three real 0x83 wrappers and five real
// WeaponStance packets, replayed through this server's own combat parsers and writer. A combat
// parser that reads the damage field one dword early produces no error and no malformed packet —
// just a player who takes 0 damage forever, which looks exactly like "combat is not wired up yet".
// See ZoneCombat.SelfCheck.
//
// It sits BELOW the five --dump-* early-returns AND the --dump-inventory probe on purpose: those
// instruments are byte-diffed against archived runs, and their console logs are part of what gets
// compared. Nothing about combat belongs in a packet-layout dump.
ZoneCombat.SelfCheck();

// ROUND 28 retail-combat (one line). The retail Pre-Season 3 damage table covers a handful of the
// 126 weapon definitions this server ships, and which handful is a fact the log must state rather
// than a fact somebody has to go and read the source for. Prints the mapped/unmapped census, the
// guns the KOTK loot can actually put in a hand, and every switch position. See ZoneRetailBalance.
ZoneRetailBalance.Census();

// ROUND 25 combat-oracle (one line). The ability manager is the packet that decides whether the
// client will arm the item in the hand at all, and it is built from a DATASHEET COLUMN — read the
// 2017 sheet instead of the 2016 one and the fists silently lose their ability with nothing on the
// wire looking wrong. This rebuilds the reference server's own 315-byte packet from the reference
// server's own loadout and demands its bytes back, at every boot. See ZoneAbilities.
ZoneAbilities.SelfCheck();

// ROUND 27 combat-fixes (one line). The throwable table is a hand-built map of item id -> actor
// model, fuse and effect id, and every value in it is a number the client resolves silently: a
// wrong effect id is a grenade that goes off with no bang, a wrong fuse is one that never does.
ZoneCombatThrowables.SelfCheck();

// ROUND 29 combat-proof (one line). The medical cast bar writes a 67-byte InteractionStart with
// three fields the loot writer leaves zero; if any of them moves, a bandage runs a bar of the
// wrong length or none at all, and the client's right-click menu stays dead until the Stop lands.
ZoneMedical.SelfCheck();

// ROUND 33 r33-items (three lines). Stamina is 99 of the reference implementation's 123 ResourceEvents and this
// server sent none; the staging compound holds no ground loot on the reference wire and its five doors wear
// a different model than our zone data resolves; RemoteWeapon.Reset is the packet that registers
// a drawn gun with every viewer. Each prints its model and its switch positions so a click-test
// log states them rather than leaving a reader to infer them from a packet stream.
ZoneStamina.Announce();
ZoneCompoundLoot.Announce();
ZoneItemsSelfTest.SelfCheck();

// WAVE r21-match-flow. One line naming every switch and, above all, whether the parachute hook is
// wired — a drop with ParachuteDeployer null is a freefall, and "the chute did not open" must be
// readable at boot rather than diagnosed from a recording.
ZoneMatchFlow.SelfCheck();

// ROUND 21 menu wave. Prints the reference-camera md5s a click-test log can be checked against,
// and rebuilds the two BUILT packets of this wave (GameTimeSync, Audio.SetSwitch) against the
// reference's own captured bytes. Below the --dump-* early-returns for the same reason the combat
// check is: those dumps are byte-diffed against archived runs and their console output is part of
// the comparison. See ZoneMenuReplies.SelfCheck.
ZoneMenuReplies.SelfCheck();

// ROUND 29 sky wave. Two [SKY] lines: which weather row is on the wire (fixed King of the Kill
// 2 pm sky vs the reference implementation's captured block), every field that moved and the sky-XML filename, and
// the frozen game clock that actually positions the sun. A click-test log is read for these.
ZoneSky.PrintBootLine();

// ROUND 29 effect-id audit. Names every composite-effect id this client build has itself reported
// missing, and how many the server held back this boot. The ProjectileDefinitions audit line
// (printed earlier, when that table is built) says which rows were rewritten.
ZoneEffects.PrintBootLine();

// ROUND 29 skin wave. Which wardrobe strips are SELECT_PREVIEW_ONLY (helmets 2827/2172, ghillie
// 2570, armour slot 10, weapons 11/12) and therefore worn only on a LOOTED base item, plus the
// three switches a bisect flips. See ZoneSkinGating.
ZoneSkinGating.LogBoot();

// ROUND 22 dev-console wave. Prints the AddWorldCommand set actually pushed to the client (the reference's
// 172 plus this server's own names), the command registry, flhash("HELP") against the one hash
// measured off the real client, the admin sources, and how to open the console. See ZoneAdmin.
ZoneAdmin.SelfCheck();

// ROUND 33 (r33-console). The four packets the 2026-08-22 ADMIN capture proved the reference server sends
// and ours did not: the login/match sun-axis ChatText, the Voice 82 0b reply, its Alt+M TextAlert
// and PlayDialogEffect(self, 0). Each is rebuilt and compared against the captured hex at boot.
ZoneConsoleParity.SelfCheck();

// ROUND 23 console-tooling wave. Names every c2s opcode the round-22 click-test counted as
// UNHANDLED and says what this server now does with each — including where the client's own
// uploaded logs (0x48, 17 KB/session, previously discarded) are written. See ZoneClientTelemetry.
ZoneClientTelemetry.SelfCheck();

// DOORS AND LOOT. Four writers whose bytes were produced by running the CLICK-PROVEN 1087
// reference server's own packers as an oracle (tools/tsoracle/inventory/pack.js). Each check
// compares this server's writer against those bytes at every boot, for the same reason combat's
// does: a proximity element one field short, an interaction packet at the wrong length or a
// container error with a 2-byte header all fail SILENTLY on this protocol — the client clamps its
// cursor, sets a sticky fail flag, and says nothing. See ZoneProximity / ZoneLoot / ZoneItemUse /
// ZoneContainers.
ZoneProximity.SelfCheck();

// r22 self-visibility, one line: the switch the bot rig cannot exercise, proved offline.
ZoneWorldStream.DespawnSelfCheck();
ZoneLoot.SelfCheck();
ZoneItemUse.SelfCheck();
ZoneContainers.SelfCheck();

// ROUND 22. The loadout packet is the one the inventory WINDOW is built from, and round 21 sent it
// with one slot in it — which is the whole zero-c2s diagnosis. This check replays the capture's own
// 660 bytes through our writer and demands them back. See ZoneLoadout.
ZoneLoadout.SelfCheck();

// ROUND 35 (r35-dropanim) — THE HAND. Emptying equipment slot 7 is not the same as putting the
// fists back into it, and the difference is one 95 02 the server never sent: the user's "guns can
// now be dropped but the animations still pretend you are holding a gun". This line prints the
// sheet values the rule depends on, all of which fail silently. See ZoneHandReset.
ZoneHandReset.SelfCheck();

// ROUND 27 (r27-quick-slots) — WHICH KEY REACHES WHICH ITEM. Prints the quick-use table this boot
// will actually apply: slot 40 = Q (ConsumeItem1), slot 41 = E (ConsumeItem2), slot 5 = key 5, and
// the ItemClassMappings rows that are the ONLY reason a medical item can reach any of them. A click
// test never has to guess where a first aid kit landed. See ZoneQuickSlots.
ZoneQuickSlots.SelfCheck();

// ROUND 35 (r35-hotbar) — WHICH NUMBER KEY DRAWS WHICH SLOT, and what is in the two the user
// named. USER RULING (c) is "4 for fists, 5 for binoculars", and the client's own
// LoadoutSlots.SLOT_INPUT_ACTION column crosses the numbering (action Slot4 -> loadout slot 7,
// action Slot3 -> loadout slot 4), so this line prints the join rather than leaving a click-test
// to infer it. See ZoneHotbar.
ZoneHotbar.SelfCheck();
        ZoneInteraction.SelfCheck();   // ROUND 23 — the 0x09/0x0015 panel-pickup reader

// ROUND 25 (interaction-oracle) — Replication.CreateComponent, the packet that makes an entity
// interactable. Rebuilds two packets lifted byte-for-byte out of the 19:36 reference session. A
// wrong length or a wrong hash here is SILENT: the entity simply has no [F] prompt. See
// ZoneReplication.
ZoneReplication.SelfCheck();

// ROUND 34 (r34-doors) — the door TOGGLE rule, beside the door SPAWN rule that ZoneDoors already
// prints. "The door doesn't open" and "the door isn't smooth" are the same defect (a held F key
// re-fires the interaction every ~165 ms and the second fire reversed the swing), so the guard
// that stops it has to be visible at boot. See ZoneDoors.ReferenceDoorToggle.
ZoneDoors.SelfCheck();

// ROUND 39 (r39-pickup) — the loot promotion beside the door one it copies: every ground item's
// spawn burst ends with the 0xdb that takes it off the client's entity-update throttle, so a
// press lands on an interact component that is polled every frame, not every ~100 ms. See
// ZoneSnappyPickup.
ZoneSnappyPickup.SelfCheck();

// ROUND 24 — THE GATE. Not a packet check: a census of the eight things the CLIENT requires
// before a drag or a context-menu click is allowed to become a packet, and which of them this
// server satisfies. Three click tests have ended with nine window opens and zero c2s inventory
// packets, and the client refuses silently — no log, no Container.Error. This is the boot line
// that tells the next reader which conditions were met, so the next failure can be attributed in
// one glance instead of one round. See ZoneInventoryGate.
ZoneInventoryGate.SelfCheck();

// ...and the end-to-end driver. Streams a door, opens it, proves the broadcast and the
// already-open restatement; drops an item, proves it becomes a real world entity everyone can
// see, picks it back up through the 0xad2b path, proves the removal reaches everybody; drags an
// item between bag slots through the real 0xc9 routing; equips a weapon and proves it lands in
// equipment slot 7. Two synthetic sessions, no socket, the REAL dispatch path — see
// ZoneWorldSelfTest for why every one of these failures is otherwise invisible.
//
// Below the --dump-* early-returns, like the combat probe, because it mutates world and session
// state and nothing about that belongs in a byte-frozen packet dump.
if (args is ["--selftest-world"])
{
    ZoneWorldSelfTest.Run();
    return;
}

// ROUND 22, the loot-reachability agent. Two questions a dump cannot answer and a bot cannot
// reach: does the proximity panel list what is at the player's FEET (replayed at the exact
// coordinates the 2026-08-20 19:35 click test logged 22-32 rows at), and does the match drop put
// the roster somewhere there is loot. Reads the real seeded world, mutates nothing, so it sits
// with the other world-reading self-tests below the byte-frozen dumps. See Zone\ZoneReachSelfTest.cs.
if (args is ["--selftest-reach"])
{
    ZoneReachSelfTest.Run();
    return;
}

// ROUND 22, the inventory agent's regression harness. The whole 1087 inventory loop offline:
// starter loadout, pickup, stack merge, drag, split, equip into the hands, the hotbar key,
// unequip, bandage + ResourceEvent, backpack capacity, drop, and the refusals. Same placement and
// the same reason as --selftest-world: it mutates session state, so it lives below the byte-frozen
// dumps. See Zone\ZoneInventorySelfTest.cs.
if (args is ["--selftest-swap"])
{
    Environment.ExitCode = ZoneSwapSelfTest.Run() ? 0 : 1;
    return;
}

if (args is ["--selftest-inventory"])
{
    // ROUND 33 r33-items: the drop / shred / SelectLoadout chain-order checks. Here rather than at
    // boot because they drive the real handlers and the real drop puts an entity in the world.
    ZoneItemsSelfTest.WireChecks();

    // ROUND 34 r34-inventory: unequip / shred / drop-and-re-pickup / backpack model. Same
    // placement and the same reason — every one of them drives a real handler.
    ZoneR34InventorySelfTest.Run();

    // ROUND 35 r35-dropanim: the drop -> stance assertion. Emptying equipment slot 7 must be
    // followed by the fists going back into it, or the client keeps the dropped weapon's pose.
    ZoneR35DropAnimSelfTest.Run();
    // ROUND 35 r35-parachute: the character-access ledger — no grant nobody asked for, one revoke
    // when the panel closes, and nothing outstanding when the drop teleports the player. See
    // Zone\ZoneDropAccess.cs.
    ZoneDropAccess.Run();
    // ROUND 35 r35-clothes: the worn cosmetics are real items — sheet, the reference's three capture clicks,
    // drop/shred on a projected row, and the world-entry re-declaration the context menu needs.
    // Same placement and the same reason: the drop probe puts an entity in the world.
    ZoneR35ClothesSelfTest.Run();

    // ROUND 36 r36-inventory: the world-ready re-declaration. The transfer-burst ItemAdds are
    // dropped (pc-data destroyed by ClientBeginZoning), so the flat item store is empty in-world
    // and both the right-click menu (M3) and the hotbar SelectSlot go dead. This drives the real
    // ClientIsReady #2 re-declaration.
    ZoneR36InventorySelfTest.Run();

    // ROUND 38 r38-autowear: a garment picked up into an EMPTY loadout slot is worn (the reference's
    // 11 02 | 87 04 | a1 05 | 95 02), an occupied slot still bags it. Drives the real
    // ZoneLoot.Drop / ZoneLoot.Pickup / TryGrant, so it sits with the other world-mutating checks.
    ZoneR38AutoWearSelfTest.Run();

    ZoneInventorySelfTest.Run();
    return;
}

// VEHICLES (wave r21). Same idea, same placement, same reason: every mount/vehicle writer re-packed
// and compared to the TS 1087 oracle. A ⚠️ on this line means a player will silently fail to get
// into a car — see ZoneVehicleProbe.
ZoneVehicleProbe.SelfCheck();

// ROUND 35 (r35-vehicle). The two things the 19:53 click test said a car does not do: break a
// fence and burn fuel. Both boot lines name their switch and their evidence.
ZoneDestructibles.SelfCheck();
ZoneVehicleResources.SelfCheck();

// ...and a way to READ that self-check without binding a socket. `--selfcheck-combat` is to
// ZoneCombat what `--selftest-soe` is to the reliable channel: the check has already run one line
// above, so this only decides whether the process goes on to become a server. It exists because
// the combat wave was developed alongside a live click-test session that owns UDP 20042/60000, and
// "run the server to read one line of output" is not a thing two sessions can both do.
// Round 22, weapon-defs agent. One line: the weapon table is a 245 KB data asset joined to a
// schema asset, and both can rot without any packet looking wrong — this proves the packet the
// client gets is still byte-identical to the reference packer's, offline, in under a second.
if (args is ["--selftest-weapondefs"])
{
    Environment.ExitCode = ZoneWeaponDefinitions.SelfTest() ? 0 : 1;
    return;
}

// Round 22, appearance-table agent. One line, and the same shape as --selftest-weapondefs: the
// skin table is now a 664 KB capture asset, and "the client did not complain" is never evidence on
// 1087 (a mid-packet desync is silent). This packs the packet the client would get, decodes it
// BACK, and asserts the decoded rows are the reference implementation's - offline, no socket.
if (args is ["--selftest-appearance"])
{
    Environment.ExitCode = ZoneDynamicAppearance.AppearanceSelfTest() ? 0 : 1;
    return;
}

// ROUND 23, speed-fix agent. The 21:16 click ran at 9.07 u/s because the sprint was applied
// TWICE - the client from StatId.SprintSpeedModifier, then the server's fallback folded the SAME
// x1.30 into the BASE. Neither half was wrong on its own, and the round-22 accumulation check
// passed throughout, because it only ever compared the server against itself. This one multiplies
// in what the CLIENT contributes and asserts the total per phase: pre-ready, release, sprint
// on/off, and the regression itself.
if (args is ["--selftest-speed"])
{
    ZoneSpeed.SelfCheck();
    Environment.ExitCode = ZoneSpeedSelfTest.Run() ? 0 : 1;
    return;
}

// Round 23, character-render agent. Offline, no socket: the two captured equipment packets
// rebuilt byte-for-byte, the grey legs on a tintable mesh, the six category-dressed tiles wearing
// their own meshes, the held weapon carrying a real appearance row, and the escrow account-item
// packet in the capture's row shape.
if (args is ["--selftest-render"])
{
    bool render = ZoneCharacterEquipment.RenderSelfTest();

    // ROUND 35 r35-clothes (one line): a cosmetic that has been dropped must be gone from the
    // 0x9501 this server would build next. See ZoneR35ClothesSelfTest.RenderChecks.
    bool clothes = ZoneR35ClothesSelfTest.RenderChecks();

    Environment.ExitCode = render && clothes ? 0 : 1;
    return;
}

if (args is ["--selfcheck-combat"] or ["--selftest-combat"])
{
    // The end-to-end half. It registers two synthetic players, kills one and tidies up, which is
    // why it does NOT run on a normal boot the way the pure self-check above does.
    ZoneCombat.OfflineProbe();

    // ROUND 39 (r39-npc). The practice target is a second player shot through the same dispatch,
    // so its proof belongs in the combat selftest: /target, the remote-player burst, four AR-15
    // hits, the ragdoll, the kill feed, the body clearing. Exit code 1 on any failure.
    if (ZonePracticeTarget.SelfTest() > 0)
    {
        Environment.ExitCode = 1;
    }

    // ROUND 35 r35-dropanim. The hand is a COMBAT state as much as an inventory one: a character
    // whose right hand has no attachment poses with the last weapon it held. Run here too so the
    // combat selftest cannot go green over a server that disarms nobody.
    ZoneR35DropAnimSelfTest.Run();
    return;
}

// Round 21, accounts agent. Deliberately AFTER every --dump-* early return: a dump must not
// create a save directory or print a census, so the six instruments stay exactly what they were.
AccountStore.Load();

// ROUND 31 (r31-ticket), two calls, and they sit here for the same reason AccountStore.Load does:
// a --dump-* run must not print an account banner or create an outbox directory, or the six
// byte-frozen instruments stop being comparable with their archived runs.
//
// Announce() says in one block which server this is - dev (any string is an account) or public
// (only a signed lp2 ticket plays). ResultQueue.Start() reads back anything a previous run still
// owes the website and starts the retry loop.
LoginServer.Account.AccountTicket.Announce();
LoginServer.Account.ResultQueue.Start();

var login = new LoginPacketHandler(loginReplyBlob);
var zone = new ZonePacketHandler();

// What a client is TOLD to dial for the zone, printed before any client can arrive. Both sockets
// below bind IPAddress.Any, so the bind lines that follow say nothing about this — and being told
// the wrong thing fails on the CLIENT, silently, with an empty server log. This line is the only
// place that mismatch is visible without a packet capture. See LoginPacketHandler.ZoneAddress.
Console.WriteLine(
    $"[login] advertising zone address {LoginPacketHandler.AdvertisedZoneAddress} to clients "
        + "(override with H1Z1_ZONE_ADDRESS; it is a dialled address, not a bind address)");

// Bind ports. The defaults are what every client config in this project dials (20042 login,
// 60000 zone). The env overrides exist so that several development copies of this server — one
// per agent worktree — can run live side by side on one machine for smoke tests; a client can be
// pointed at any of them by editing its ClientConfig.ini Server= line. When H1Z1_ZONE_PORT is
// overridden, H1Z1_ZONE_ADDRESS must name the same port, because the advertised address is what
// the client dials after CharacterLoginReply (see LoginPacketHandler.AdvertisedZoneAddress).
int loginPort = BindPort("H1Z1_LOGIN_PORT", 20042);
int zonePort = BindPort("H1Z1_ZONE_PORT", 60000);
if (zonePort != 60000 && Environment.GetEnvironmentVariable("H1Z1_ZONE_ADDRESS") is not { Length: > 0 })
    Console.WriteLine($"[zone] ⚠ H1Z1_ZONE_PORT={zonePort} but H1Z1_ZONE_ADDRESS is unset — clients will be told to dial 127.0.0.1:60000 and hang at the character screen. Set H1Z1_ZONE_ADDRESS=127.0.0.1:{zonePort}.");

var loginServer = new SoeServer(loginPort, "login", login.Handle, name => name == "LoginUdp_11");

// This predicate decides encryption at SessionRequest ONLY, which is why the zone — announcing
// "ExternalGatewayApi_3" — starts in the clear. That is correct and load-bearing: with RC4 on
// from the first packet, the zone's opening gateway byte decodes to 0xaa instead of
// LoginRequest(0x01).
//
// But the zone does NOT stay in the clear. ZonePacketHandler turns RC4 on when it handles that
// gateway LoginRequest, before replying — so the encryption_key in CharacterLoginReply IS for
// this channel, just not from the handshake. An earlier comment here said the zone is never
// encrypted; that was wrong and cost a session.
var zoneServer = new SoeServer(zonePort, "zone", zone.Handle, name => name == "LoginUdp_11");

// The zone keeps its own per-endpoint table, and it only ever replaces an entry — so a client that
// crashes or falls off a NAT would leave its ZoneSession (and that session's whole streamed-entity
// set) behind forever, even though the SOE side now reaps the connection. This is the one line
// that stops the two tables drifting apart.
zoneServer.SessionRetired = zone.Forget;

// The match clock. Everything else this server does is a reply to something a client said, which
// meant the gas ring only advanced while somebody was still sending packets — a match that pauses
// when nobody is playing. The zone's 250 ms resend sweep is the one wall-clock loop in the process
// and it already holds the lock that makes all this state single-threaded, so the tick rides it.
// See SoeServer.OnSweep and ZoneMatch.OnSweep.
// ROUND 29 scale hook (one call, FIRST in the tick). ZoneJoinAdmission releases held login
// bursts; running it ahead of the match/menu ticks keeps a released burst first in that client's
// queue, which is the ordering the un-held path had.
zoneServer.OnSweep = () =>
{
    ZoneJoinAdmission.OnSweep();
    ZoneMatch.OnSweep();
    ZoneMenuReplies.OnSweep();

    // ROUND 33 (r33-console, item 3), ONE CALL. the reference implementation's `Tap Alt + M to toggle voice chat
    // muting.` TextAlert lands 3.02 s after the reference's voice reply; this is the tick that fires it.
    ZoneConsoleParity.OnSweep();

    // ROUND 35 (r35-vehicle, item 2). The reference runs a per-vehicle 3 s setTimeout
    // (entities/vehicle.ts:1120-1157); this server runs ONE clock (law 8), so the fuel burn rides
    // the same 250 ms sweep and a vehicle whose engine is off simply is not due. See
    // ZoneVehicleResources.OnSweep.
    ZoneVehicleResources.OnSweep();

    // ROUND 35 (r35-vehicle, item 1). A client that joins after a fence was flattened has to be
    // told the fence is gone; empty and free until the first prop breaks.
    ZoneDestructibles.OnSweep();
};

Console.WriteLine(ZoneJoinAdmission.Census());
Console.WriteLine(ReliableOutputStream.ScaleCensus());
Console.WriteLine(ReliableOutputStream.Rc4InPlaceSelfCheck());

// Real-time forwards. The zone's visibility fan-out queues packets for clients that did not send
// anything, and until this line the ONLY things that ever drained a client's queue were that
// client's own inbound datagrams and the 250 ms sweep — so a viewer standing still watching
// somebody else move received their movement in 250 ms clumps. This hands the zone the transport's
// drain so a forward leaves on the datagram that produced it, which is what the reference does
// (soeoutputstream.ts:112-119's queueMicrotask). See SoeServer.RequestFlush and
// ZonePacketHandler.EagerFlushForwards, the off-switch.
ZonePacketHandler.RequestEagerFlush = zoneServer.RequestFlush;

// The login endpoint has a per-endpoint table of its own now — which character each connecting
// client is being SHOWN — so it needs the same hook. It drops the mapping and not the character:
// a client leaves this endpoint as a matter of course the moment it moves to the zone, and the
// zone is about to look that same character up by id. See LoginPacketHandler.Forget.
loginServer.SessionRetired = login.Forget;

// ROUND 29 (r29-scale): account saves are coalesced onto a background writer now
// (AccountStore.OffGateAccountSave), so a clean shutdown has to drain them. Ctrl+C cancels the
// token above rather than killing the process, which is what makes this reachable.
AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    AccountStore.FlushPending();

    // ROUND 31: the outbox is durable on disk, so a shutdown does NOT try to drain it - anything
    // still owed is picked up by the next boot. All this does is stop the retry loop cleanly and
    // say what is outstanding, because "17 match results owed" in the shutdown log is the one
    // place anybody will ever notice that the website has been down all evening.
    LoginServer.Account.ResultQueue.Stop();
    Console.WriteLine(LoginServer.Account.ResultQueue.Census());
};

await Task.WhenAll(
    loginServer.RunAsync(shutdown.Token),
    zoneServer.RunAsync(shutdown.Token));

AccountStore.FlushPending();
LoginServer.Account.ResultQueue.Stop();
Console.WriteLine(LoginServer.Account.ResultQueue.Census());

static int BindPort(string variable, int fallback)
{
    string? raw = Environment.GetEnvironmentVariable(variable);
    if (string.IsNullOrWhiteSpace(raw)) return fallback;
    if (int.TryParse(raw.Trim(), out int port) && port is > 0 and < 65536) return port;
    Console.WriteLine($"[boot] ⚠ {variable}=\"{raw}\" is not a UDP port; using {fallback}");
    return fallback;
}
