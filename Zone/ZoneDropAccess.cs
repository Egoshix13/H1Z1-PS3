using System;
using System.Collections.Generic;
using System.Net;
using LoginServer.Login;
using LoginServer.Soe;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 35 (r35-parachute) — "inventory still opens when you parachute", second attempt.</b>
/// Round 34 proved the chute is not a car and stripped its access burst; the window still threw
/// itself open on the 19:53 click-test. This file is the answer to the question round 34 left
/// open: <i>what state is the client holding that makes its post-teleport HUD rebuild put the Tab
/// panel back?</i> The answer is a <b>server-set UI variable</b> — the character-access bool that
/// <c>f1 01 AccessedCharacter.BeginCharacterAccess</c> writes and that nothing this server ever
/// wrote back to FALSE.
///
/// <para><b>WHAT THE PLAYER SAW.</b> Recording <c>out\recordings\session_20260822-195354.mkv</c>
/// at <c>t = 81 s</c> (19:55:15, four seconds after the drop): the full INVENTORY panel —
/// EQUIPPED / CARRYING 0/300 / PROXIMITY / INTERIOR, "[TAB|ESC] Close" at its foot — drawn over
/// the open canopy, with "Revealing safe zone in 1:56" beside it. Nobody pressed Tab. At
/// <c>t = 84 s</c> the user has closed it by hand and the canopy is clear.</para>
///
/// <para><b>THE TIMELINE, PAIRED.</b> Server log <c>out\wave20260822-r35\click-2\
/// server.log.utf8.txt</c> (no timestamps), client logs (LOCAL timestamps + a millisecond
/// clock):</para>
/// <code>
///  client 19:55:11  CommandQueue.log         Doing: kotkdrop
///  server 2557      [ADMIN] /kotkdrop        phase Lobby -> Dropping
///  server 2566      [MOUNT] parachute deployed 0xd000000000000001 model=9374
///  client 19:55:11  LoadingScreen.txt 10882710
///                   "Detected large camera movement delta from (-237.65, 508.48, -4892.45) to
///                    (2533.69, 1502.04, -1508.20) dist (4374.18) - loading screen forced"
///  server 2591-2643 [UI] Hud*Window close x14   the client tears its HUD down
///  server 2647      [UI] LoadingScreenWindow open
///  server 2666      [UI] LoadingScreenWindow close     (client 19:55:13, ms 10884274)
///  client 19:55:13  LoadedAssets.log 10884397/10884421  TabNavigationBackground.gfx,
///                                                       TabNavigationWindow.gfx  RE-LOADED
///  server 2742-2872 [UI] Hud*Window open x14  +  TabNavigationBackground (2805),
///                   TabNavigationWindow (2809) and InventoryWindow (2822) — THREE WINDOWS THAT
///                   WERE NOT IN THE TEARDOWN AND THAT THE PLAYER HAD CLOSED AT 2525-2535
///  server 3011      [UI] InventoryWindow close      the user closes it by hand
/// </code>
///
/// <para><b>THE JUMP OPEN IS NOT ONE.</b> The round-35 brief reads <c>[UI] InventoryWindow open</c>
/// at line 2500 as "at the jump, before the chute deploy at 2566". It is not: 2417/2421 are
/// <c>TabNavigationBackground</c> + <c>TabNavigationWindow</c> <b>open</b> (the player's own Tab
/// press in the lobby, client 19:55:02, the frame in which <c>InventoryWindow.gfx</c> is loaded
/// for the first time), 2428 is open #1, 2480 close, 2487/2496 <c>CraftingWindow</c> open/close —
/// the player walking the tab strip — 2500 is open #2 as the strip falls back to the Inventory
/// page, 2525/2531/2535 close the whole stack, 2543 opens the Console, and only then, at 2557,
/// does <c>kotkdrop</c> arrive. Opens #1 and #2 are the player. <b>Only open #3 (line 2822) is
/// unsolicited</b>, and it is the one the user is complaining about.</para>
///
/// <para><b>THE CENSUS — WHAT WE SEND AT THE JUMP AND AT THE DEPLOY.</b> Taken with round 34's
/// per-connection trace (<c>H1Z1_S2C_TRACE=1</c>) on a live bot driven through the real
/// <c>kotkdrop</c> on ports 35142/35143, every s2c packet from the drop command to +10 s past the
/// mount (<c>out\wave20260822-r35\parachute\burst\server-baseline.log</c>):</para>
/// <code>
///   drop burst   cf 11 · cf 10 · cf 0f · cf 09 · cf 16 · cf 15 · 06 05 · 11 xx UpdateLocation
///                · d8 f2 (the canopy) · 83 00 · 0f 20 · a1 05
///   mount burst  0f 3b · 11 39 · a1 06 · 89 01 · 71 02 · 89 02 · dc 07 · 8e 00   (x3 resync)
///                · 95 01
///   world stream d7 / eb 04 pairs, 09 40, 8e 00, 1d e0, cf 10/0f/09
/// </code>
/// <para>There is <b>no <c>f1 01</c>, no <c>c9 02</c>, no <c>c9 06</c>, no <c>87 04</c> and no
/// <c>11 02</c> anywhere in the drop or the deploy</b> — round 34's fix held, and the packet that
/// opens the window is therefore not sent at the moment it opens. The only inventory-family
/// packets of the whole session are the three at world release (<c>c9 02</c> + <c>c9 06</c> +
/// <c>f1 01</c>, server.log:2337-2339) and the four-packet bundle that answers each
/// <c>InventoryWindow open</c>. Both are minutes older than the drop.</para>
///
/// <para><b>ELIMINATION.</b></para>
/// <list type="number">
/// <item><b>It is not a packet sent at the deploy</b> — the census above, and no s2c packet at all
///   falls within 100 ms before <c>TabNavigationBackground open</c> at 2805 (the next thing we
///   send is the <c>11 20</c> freeze that ANSWERS <c>TabNavigationWindow open</c>).</item>
/// <item><b>It is not "the client restores whatever it had built".</b> In the same session the
///   player had also instantiated <c>CraftingWindow</c> (2487) and had the <c>Console</c> OPEN
///   across the teleport (2543 open, 2654 close). Neither comes back in the rebuild. The restore
///   is selective, and what it selects is the Tab/Inventory stack.</item>
/// <item><b>It is not the first rebuild's behaviour.</b> The lobby entry earlier in the same
///   session is the same forced loading card (<c>dist (5199.90)</c>, client 19:54:57) and the same
///   HUD rebuild, and it restores <b>14</b> windows and no Tab — because at that instant the
///   server had not yet sent the world-release <c>f1 01</c> (it goes out at 2339, after the 14
///   windows open at 2254-2313).</item>
/// <item><b>the reference implementation's live server never sends the packet at all.</b>
///   <c>out\ingest-admin-20260822-part1</c> is seven SOE sessions including a whole match with six
///   Tab opens, and opcode <c>0xf1</c> <b>does not appear once</b>, in either direction, in any of
///   them. the reference's client never opens the Tab panel unbidden.</item>
/// </list>
///
/// <para><b>THE MECHANISM, FROM THE CLIENT'S OWN CODE.</b> The apply for <c>f1 01</c>
/// (<c>FUN_140602960</c>, <c>out\begincharacteraccess_apply_20260815.c</c>) takes the self branch
/// when <c>objectCharacterId == own characterId</c> and does exactly two things:</para>
/// <code>
///   if (local_res18 == local_res10) {                         // object == own characterId
///     bVar8 = local_res10 == *(longlong *)(param_2 + 0x20);   // ... and mutator == self
///     *(bool *)(param_1 + 2) = bVar8;                         // the access-rights bool
///     FUN_140badf30(param_1[5],bVar8);                        // PUSHED INTO A UI VARIABLE
///     return;
///   }
/// </code>
/// <para>That second line is the one that matters here: the bool is not private state, it is
/// published to the UI layer, and UIRoot has an <c>EVENT_BEGIN_CHARACTER_ACCESS</c> slot to go
/// with it. Nothing in rounds 25-34 ever wrote it back to FALSE — this server has sent 12
/// <c>f1 01</c> and <b>zero</b> <c>f1 02</c> in the click session — so from the first world
/// release onward the client believes a character access is live, forever. A HUD teardown does
/// not clear a UI variable; the rebuild reads it and puts the panel it belongs to back. That is
/// why the second rebuild differs from the first, why the Console and the Crafting page do not
/// come back with it, and why the reference implementation's client never does this.</para>
///
/// <para><b>THE FIX.</b> Two halves, one switch.</para>
/// <list type="number">
/// <item><b>Stop granting access nobody asked for.</b> The world-release burst
///   (<see cref="ZoneInventory.InitializeContainers"/>) announces the carrying container with
///   <c>c9 02</c> + <c>c9 06</c> and no longer appends <c>f1 01</c>. The window-open bundle still
///   ends with <c>f1 01</c>, exactly as the reference session does in all nine of its opens — so
///   the client is granted mutable access at the moment it opens the window, and only then.</item>
/// <item><b>Revoke it when the window closes, and again before the drop teleports the
///   player.</b> An <c>InventoryWindow close</c> and the drop burst each carry one revoke. After
///   that, the client's access UI variable is FALSE whenever no inventory is on screen, which is
///   the state the rebuild reads.</item>
/// </list>
///
/// <para><b>WHAT A REVOKE IS ON THE WIRE.</b> Two shapes, and the default is the one whose client
/// effect is proven line by line rather than the one that merely exists.</para>
/// <list type="bullet">
/// <item><b>Default — <see cref="RevokeShape.BeginWithNoMutator"/>:</b> the same 32-byte
///   <c>f1 01</c> this server already sends, byte-identical to the reference's, with
///   <c>mutatorCharacterId = 0</c>. The decompile above then computes <c>bVar8 = false</c>,
///   writes the bool FALSE, pushes FALSE into the UI variable and <c>return</c>s — it cannot
///   touch the item store, the container set or the loadout, because the self branch returns
///   before any of that code. This is not an invented layout: it is the reference's own packet
///   with one field carrying the value that means "no mutator".</item>
/// <item><b>Lever — <see cref="RevokeShape.EndCharacterAccess"/>:</b> <c>f1 02 00</c> +
///   the 8-byte characterId, 11 bytes, the reference session's own revoke
///   (<c>refsessions\20260821-193623\packets.log:17651</c>, <c>f10200 02d7a00f79e5a6f4</c>, the
///   parachute's guid at its dismount, immediately followed by <c>87 04 · a1 05 · c9 02 ·
///   f1 01</c> restoring the self access). Its byte layout is oracle-proven; what its handler
///   (<c>FUN_140602c90</c>) does on a SELF guid is not decompiled, and a revoke that clears the
///   accessed entity's item list would be clearing the player's own. Flip to it if the default
///   does not clear the panel.</item>
/// </list>
///
/// <para><b>WHAT WOULD REFUTE THIS.</b> One click-test with <see cref="NoUnsolicitedAccessOnDrop"/>
/// ON: if the inventory still opens itself under the canopy, the access UI variable is not the
/// restore's input and the remaining candidate is the client's own widget bookkeeping — in which
/// case nothing this server sends can prevent it and the fix is to stop teleporting across the
/// map mid-session (the reference server has ONE world entry and ONE loading card for the whole match; ours
/// has two). That is a match-flow change, not a parachute one, and it is written up as open
/// question 1.</para>
/// </summary>
internal static class ZoneDropAccess
{
    /// <summary>
    /// <b>SWITCH (round 35, r35-parachute), DEFAULT TRUE — no character access this client did
    /// not ask for, and none left standing when the drop teleports it.</b>
    ///
    /// <para>ON: world release sends no <c>f1 01</c>; an <c>InventoryWindow close</c> and the drop
    /// burst each revoke the access. OFF restores <c>1e3740f</c> exactly — the world-release grant
    /// comes back and nothing is ever revoked.</para>
    /// </summary>
    internal static readonly bool NoUnsolicitedAccessOnDrop = true;

    /// <summary>
    /// Half one, separately flippable. True (default): the world-release container announce is
    /// <c>c9 02</c> + <c>c9 06</c> only. False: the round-25 <c>f1 01</c> goes back on the end of
    /// it, and the revokes below then have to carry the whole fix on their own.
    ///
    /// <para>Flip this to FALSE first if the click-test shows the right-click menu losing its
    /// EQUIP/REMOVE rows <b>before</b> the first Tab press of a session — the access bool is what
    /// gates them (<see cref="ZoneInventoryGate"/> condition 1), and the window-open bundle is
    /// then the only thing that sets it.</para>
    /// </summary>
    internal static readonly bool NoAccessGrantAtWorldRelease = true;

    /// <summary>Half two (a). True (default): an <c>InventoryWindow close</c> UIEvent is answered
    /// with a revoke, so the client's access variable is FALSE whenever the panel is not on
    /// screen.</summary>
    internal static readonly bool RevokeAccessOnWindowClose = true;

    /// <summary>Half two (b). True (default): the drop burst carries a revoke immediately before
    /// the <c>UpdateLocation</c> teleport whenever an access is outstanding — the belt to the
    /// window-close braces, because the teleport is the only moment in a match at which the client
    /// rebuilds its whole HUD from its variables.</summary>
    internal static readonly bool RevokeAccessBeforeDropTeleport = true;

    /// <summary>
    /// Ignore Tab/Inventory <c>open</c> UIEvents emitted by the client's HUD rebuild while a
    /// parachute drop is active. The 2026-08-23 trace proved the pre-teleport revoke worked, then
    /// the rebuilt client emitted fresh opens and the ordinary handler granted them again.
    /// </summary>
    internal const bool SuppressInventoryOpenDuringDrop = true;

    /// <summary>The two wire shapes a revoke can take. See the class remarks.</summary>
    internal enum RevokeShape
    {
        /// <summary>The reference's 32-byte <c>f1 01</c> with <c>mutatorCharacterId = 0</c>.
        /// Default: its client effect is the decompiled self branch, which writes the bool FALSE
        /// and returns.</summary>
        BeginWithNoMutator,

        /// <summary>The reference's own 11-byte <c>f1 02 EndCharacterAccess</c>. Oracle-proven
        /// bytes, undecompiled handler.</summary>
        EndCharacterAccess,
    }

    /// <summary>Which shape the revokes use. The client handler at <c>FUN_140602c90</c> is now
    /// disassembled: on SELF it writes zero to access-manager +0x10 and calls
    /// <c>FUN_140badf30(..., false)</c>. The retail <c>f1 02</c> is therefore the default;
    /// <c>H1Z1_ACCESS_REVOKE=begin</c> retains the earlier diagnostic shape.</summary>
    internal static readonly RevokeShape Shape = ReadShape();

    private static int _revokes;

    private static int _grantsSuppressed;

    private static RevokeShape ReadShape()
    {
        string value = Environment.GetEnvironmentVariable("H1Z1_ACCESS_REVOKE") ?? string.Empty;

        return value.Equals("begin", StringComparison.OrdinalIgnoreCase)
            ? RevokeShape.BeginWithNoMutator
            : RevokeShape.EndCharacterAccess;
    }

    /// <summary>
    /// The world-release grant, or nothing. Called by
    /// <see cref="ZoneInventory.InitializeContainers"/> in place of the unconditional
    /// <c>BeginCharacterAccess</c> it used to append.
    /// </summary>
    internal static List<byte[]> WorldReleaseAccessGrant(ZoneSession session)
    {
        if (!NoUnsolicitedAccessOnDrop || !NoAccessGrantAtWorldRelease)
        {
            session.CharacterAccessGranted = true;
            return [ZoneInventory.BeginCharacterAccess(session)];
        }

        if (Interlocked.Increment(ref _grantsSuppressed) == 1)
        {
            Console.WriteLine(
                "[ACCESS] world release sends NO f1 01 BeginCharacterAccess — the reference implementation's live "
                    + "server sends opcode 0xf1 ZERO times across all seven sessions of "
                    + "ingest-admin-20260822-part1 (a whole match, six inventory opens), and an "
                    + "access grant nobody asked for is a UI variable left TRUE for the rest of "
                    + "the session (FUN_140602960's self branch: `FUN_140badf30(param_1[5],true)`) "
                    + "which is what the drop's HUD rebuild reads. The window-open bundle still "
                    + "grants access, exactly as the reference does. "
                    + "Switch ZoneDropAccess.NoAccessGrantAtWorldRelease");
        }

        return [];
    }

    /// <summary>
    /// One revoke, or nothing when there is no access outstanding. <paramref name="reason"/> is
    /// the greppable word that goes in the log line.
    /// </summary>
    internal static List<byte[]> Revoke(ZoneSession session, string reason)
    {
        if (!NoUnsolicitedAccessOnDrop || !session.CharacterAccessGranted)
        {
            return [];
        }

        session.CharacterAccessGranted = false;

        byte[] packet = Shape == RevokeShape.EndCharacterAccess
            ? EndCharacterAccess(session.Character.CharacterId)
            : BeginCharacterAccessWithNoMutator(session);

        Console.WriteLine(
            $"[ACCESS] {session.Remote}    character access REVOKED ({reason}) — "
                + $"{(Shape == RevokeShape.EndCharacterAccess ? "f1 02" : "f1 01 mutator=0")} "
                + $"{packet.Length} B, revoke #{Interlocked.Increment(ref _revokes)}. The client's "
                + "access-rights UI variable is FALSE again, so a HUD rebuild after this point "
                + "has no accessed character to draw a Tab panel for "
                + $"(ZoneDropAccess.NoUnsolicitedAccessOnDrop). wire="
                + $"{Convert.ToHexString(packet).ToLowerInvariant()}");

        return [packet];
    }

    /// <summary>
    /// The default revoke: the reference's own 32-byte <c>f1 01</c> with
    /// <c>mutatorCharacterId = 0</c>, which drives <c>FUN_140602960</c>'s self branch to
    /// <c>bVar8 = false</c> and returns before anything else in the function can run.
    /// </summary>
    internal static byte[] BeginCharacterAccessWithNoMutator(ZoneSession session)
    {
        var w = new PacketWriter(32);

        w.WriteUInt8(0xf1);
        w.WriteUInt8(0x01);
        w.WriteUInt8(0x00);

        w.WriteUInt64(session.Character.CharacterId);   // objectCharacterId — self, so the apply
        w.WriteUInt64(0);                               // mutatorCharacterId — NOBODY: the bool
                                                        // the self branch writes is
                                                        // (self == mutator) = FALSE

        w.WriteUInt8(1);                                // dontOpenInventory, as the grant sends it
        w.WriteUInt32(8);                               // itemsData byte length
        w.WriteUInt32(0);                               // itemsData.items — none
        w.WriteUInt32(0);                               // itemsData.unknownDword1

        return Sized(w.ToArray(), 32, "access revoke (f1 01, mutator 0)");
    }

    /// <summary>
    /// The lever revoke: <c>AccessedCharacter.EndCharacterAccess</c>, 11 bytes, the shape the
    /// reference session sends at its parachute dismount
    /// (<c>packets.log:17651 — f10200 02d7a00f79e5a6f4</c>).
    /// </summary>
    internal static byte[] EndCharacterAccess(ulong characterId)
    {
        var w = new PacketWriter(11);

        w.WriteUInt8(0xf1);
        w.WriteUInt8(0x02);
        w.WriteUInt8(0x00);
        w.WriteUInt64(characterId);

        return Sized(w.ToArray(), 11, "EndCharacterAccess (f1 02)");
    }

    /// <summary>
    /// Answer a client-generated Tab/Inventory open during an active drop without rooting the
    /// parachutist or granting inventory access. SELF selects the client handler branch proven to
    /// clear its access/UI boolean. The reply is idempotent when both widgets report an open.
    /// </summary>
    internal static List<byte[]> SuppressDropUiOpen(ZoneSession session, string uiObject)
    {
        session.InventoryWindowOpen = false;
        session.CharacterAccessGranted = false;

        List<byte[]> packets = [];
        List<byte[]> release = ZoneMovement.TransitionInventoryFreeze(
            session, freeze: false, $"{uiObject}/open suppressed during active drop");
        packets.AddRange(release);

        packets.Add(EndCharacterAccess(session.Character.CharacterId));

        Console.WriteLine(
            $"[ACCESS] {session.Remote}    SUPPRESSED {uiObject}/open during active drop — no "
                + "window bundle, no f1 01 grant, "
                + (release.Count == 0
                    ? "movement was already released (no unpaired 1e6 sent), "
                    : "one matched movement release sent, ")
                + "and retail f1 02 sent on "
                + $"self 0x{session.Character.CharacterId:x16}. FUN_140602c90's self branch "
                + "clears the access/UI bool");

        return packets;
    }

    /// <summary>Boot line, printed beside the other inventory self-checks.</summary>
    internal static void BootLine() => Console.WriteLine(
        $"[ACCESS] no unsolicited character access: NoUnsolicitedAccessOnDrop="
            + $"{NoUnsolicitedAccessOnDrop} (world-release grant off={NoAccessGrantAtWorldRelease}, "
            + $"revoke on window close={RevokeAccessOnWindowClose}, revoke before the drop "
            + $"teleport={RevokeAccessBeforeDropTeleport}, suppress drop opens="
            + $"{SuppressInventoryOpenDuringDrop}, shape={Shape}). f1 01 is now sent ONLY "
            + "in the window-open bundle the client asks for, and revoked when the panel closes — "
            + "the 19:53 click-test's inventory-under-the-canopy (round 35, r35-parachute). "
            + "H1Z1_ACCESS_REVOKE=begin restores the earlier experimental f1 01 revoke.");

    /// <summary>
    /// <c>--selftest-inventory</c> section. Drives the real world-release announce, the real
    /// window-open bundle and the real drop burst, and asserts the access ledger over all three.
    /// </summary>
    internal static int SelfTestChecks(Func<ZoneSession> newSession, Func<bool, string, int> expect)
    {
        Console.WriteLine(
            $"[ACCESS] round-35 checks — NoUnsolicitedAccessOnDrop={NoUnsolicitedAccessOnDrop} "
                + $"NoAccessGrantAtWorldRelease={NoAccessGrantAtWorldRelease} "
                + $"RevokeAccessOnWindowClose={RevokeAccessOnWindowClose} "
                + $"RevokeAccessBeforeDropTeleport={RevokeAccessBeforeDropTeleport} shape={Shape}");

        int failures = 0;

        ZoneSession session = newSession();

        try
        {
            PlayerRegistry.Add(session);

            List<byte[]> announce = ZoneInventory.InitializeContainers(session);

            failures += expect(
                announce.Exists(p => Is(p, 0xc9, 0x02)) && announce.Exists(p => Is(p, 0xc9, 0x06)),
                "world release still announces the carrying container — c9 02 + c9 06");

            failures += expect(
                !NoUnsolicitedAccessOnDrop || !NoAccessGrantAtWorldRelease
                    || !announce.Exists(p => Is(p, 0xf1, 0x01)),
                "world release sends NO f1 01 BeginCharacterAccess — the grant nobody asked for, "
                    + "and the one the reference implementation's live server never sends at all");

            failures += expect(
                !NoUnsolicitedAccessOnDrop || !NoAccessGrantAtWorldRelease
                    || !session.CharacterAccessGranted,
                "no character access is outstanding after world release");

            // The window the client DID ask for still grants access, the reference's way.
            List<byte[]> bundle = ZoneInventory.WindowOpenBundle(session);

            failures += expect(
                bundle.Exists(p => Is(p, 0xf1, 0x01)),
                "an InventoryWindow open is still answered with f1 01 — the reference grants "
                    + "access in all nine of its opens and it is the last packet of the bundle");

            failures += expect(
                session.CharacterAccessGranted,
                "the window-open grant is on the ledger, so it can be revoked again");

            // ... and closing the window takes it back.
            List<byte[]> onClose = Revoke(session, "InventoryWindow close");

            failures += expect(
                !NoUnsolicitedAccessOnDrop || onClose.Count == 1,
                "closing the inventory revokes the access — exactly one packet");

            failures += expect(
                !NoUnsolicitedAccessOnDrop
                    || (Shape == RevokeShape.EndCharacterAccess
                        ? onClose[0].Length == 11 && Is(onClose[0], 0xf1, 0x02)
                        : onClose[0].Length == 32 && Is(onClose[0], 0xf1, 0x01)
                            && MutatorIsZero(onClose[0])),
                "the revoke is the shape it says it is — f1 01 with mutatorCharacterId 0 by "
                    + "default (FUN_140602960's self branch writes the bool FALSE and returns), "
                    + "or the reference's 11-byte f1 02");

            failures += expect(
                Revoke(session, "second call").Count == 0,
                "a revoke with nothing outstanding sends nothing — no packet storm on repeated "
                    + "window closes");

            List<byte[]> closeBeforeOpen = ZonePacketHandler.HandleZonePacketForTest(
                session, UiEvent("InventoryWindow", "close"));

            failures += expect(
                !closeBeforeOpen.Exists(IsMovementModifier)
                    && !session.InventoryMovementFrozen,
                "a close before any open sends NO 1e6 release — unpaired movement multipliers "
                    + "cannot enter the client's modifier chain");

            List<byte[]> firstOpen = ZonePacketHandler.HandleZonePacketForTest(
                session, UiEvent("TabNavigationWindow", "open"));
            List<byte[]> duplicateOpen = ZonePacketHandler.HandleZonePacketForTest(
                session, UiEvent("InventoryWindow", "open"));

            failures += expect(
                firstOpen.Count(
                        p => IsMovementMultiplier(
                            p, ZoneMovement.InventoryFreezeMultiplier)) == 1
                    && !duplicateOpen.Exists(IsMovementModifier)
                    && session.InventoryMovementFrozen,
                "Tab + Inventory open reports for one overlay produce exactly one 1e-6 lock");

            List<byte[]> firstClose = ZonePacketHandler.HandleZonePacketForTest(
                session, UiEvent("InventoryWindow", "close"));
            List<byte[]> duplicateClose = ZonePacketHandler.HandleZonePacketForTest(
                session, UiEvent("TabNavigationWindow", "close"));

            failures += expect(
                firstClose.Count(
                        p => IsMovementMultiplier(
                            p, ZoneMovement.InventoryThawMultiplier)) == 1
                    && !duplicateClose.Exists(IsMovementModifier)
                    && !session.InventoryMovementFrozen,
                "Inventory + Tab close reports produce exactly one matching 1e6 release");

            // And the drop: whatever the player left open, the teleport goes out with the access
            // and movement ledgers empty.
            _ = ZoneInventory.WindowOpenBundle(session);
            _ = ZonePacketHandler.HandleZonePacketForTest(
                session, UiEvent("TabNavigationWindow", "open"));
            List<byte[]> dropRevoke = DropRevoke(session);

            failures += expect(
                !NoUnsolicitedAccessOnDrop || !RevokeAccessBeforeDropTeleport
                    || (dropRevoke.Count(p => Is(p, 0xf1, 0x02)) == 1
                        && dropRevoke.Count(
                            p => IsMovementMultiplier(
                                p, ZoneMovement.InventoryThawMultiplier)) == 1),
                "the drop burst revokes an access and emits exactly one matched movement release "
                    + "when the player left the overlay open");

            failures += expect(
                !NoUnsolicitedAccessOnDrop
                    || (!session.CharacterAccessGranted && !session.InventoryMovementFrozen),
                "nothing is outstanding once the drop burst has been built — access and movement "
                    + "ledgers are both FALSE across the teleport");

            // The live refutation: after that clean teleport the client's HUD rebuild emitted
            // these two opens anyway. Drive the exact UIEvents through the real router.
            session.Match.DropActive = true;

            List<byte[]> tabOpen = ZonePacketHandler.HandleZonePacketForTest(
                session, UiEvent("TabNavigationWindow", "open"));
            List<byte[]> inventoryOpen = ZonePacketHandler.HandleZonePacketForTest(
                session, UiEvent("InventoryWindow", "open"));

            failures += expect(
                SuppressInventoryOpenDuringDrop
                    && tabOpen.Exists(p => Is(p, 0xf1, 0x02))
                    && inventoryOpen.Exists(p => Is(p, 0xf1, 0x02))
                    && !tabOpen.Exists(p => Is(p, 0xf1, 0x01))
                    && !inventoryOpen.Exists(p => Is(p, 0xf1, 0x01))
                    && !tabOpen.Exists(IsMovementModifier)
                    && !inventoryOpen.Exists(IsMovementModifier),
                "HUD-rebuild Tab/Inventory opens during DropActive are closed with f1 02 and "
                    + "never receive a normal f1 01 grant or an unpaired 1e6 release");

            failures += expect(
                !session.InventoryWindowOpen
                    && !session.CharacterAccessGranted
                    && !session.InventoryMovementFrozen,
                "suppressed drop opens leave all three server ledgers false");

            // Closing in response can echo f1 02 back. The normal close handler deliberately
            // re-grants self access; DropActive must suppress that echo too.
            List<byte[]> closeEcho = ZoneContainers.HandleAccessedCharacter(
                session, EndCharacterAccess(session.Character.CharacterId));

            failures += expect(
                closeEcho.Count == 0 && !session.CharacterAccessGranted,
                "an EndCharacterAccess echo while airborne is not re-granted");

            _ = ZoneMovement.TransitionInventoryFreeze(
                session, freeze: true, "reset regression setup");
            session.InventoryWindowOpen = true;
            session.CharacterAccessGranted = true;
            session.ResetMovementState();

            failures += expect(
                !session.InventoryMovementFrozen
                    && !session.InventoryWindowOpen
                    && !session.CharacterAccessGranted,
                "a reconnect/session reset forgets all UI movement state without emitting wire");
        }
        finally
        {
            PlayerRegistry.Remove(session.Remote);
        }

        return failures;
    }

    // ---- live smoke ------------------------------------------------------------------------

    /// <summary>
    /// <b>LIVE PROOF, off unless asked for (<c>H1Z1_ACCESS_SMOKE=1</c>).</b> A bot cannot open the
    /// Tab panel — the window-open bundle and its revoke ride a <c>9b 05 WallOfData.UIEvent</c>
    /// that only the real client sends — so this replays the client's own two UIEvents,
    /// <c>InventoryWindow/open</c> then <c>InventoryWindow/close</c>, through the real
    /// <see cref="ZonePacketHandler"/> routing on a live session over a live socket, exactly as
    /// <c>H1Z1_CHUTE_SMOKE</c> and <c>H1Z1_TELEMETRY_SMOKE</c> already do for the packets a bot
    /// cannot send. It runs BEFORE <c>H1Z1_CONSOLE_SMOKE=kotkdrop</c> in the same position update,
    /// so the drop that follows is the click-test's situation: the player opened and closed the
    /// inventory in the lobby and then jumped.
    /// </summary>
    internal static List<byte[]> SmokeOnPositionUpdate(ZoneSession session)
    {
        if (!SmokeEnabled || !session.WorldReleased) { return []; }
        if (!SmokeDone.Add(session.Character.CharacterId)) { return []; }

        var replies = new List<byte[]>();

        // H1Z1_ACCESS_SMOKE=open replays only the OPEN, so the access is still outstanding when
        // the kotkdrop below teleports the player — which is the live proof of the drop-path
        // revoke that the open/close pair makes a no-op.
        string[] functions = SmokeOpenOnly ? ["open"] : ["open", "close"];

        foreach (string function in functions)
        {
            byte[] bytes = UiEvent("InventoryWindow", function);

            Console.WriteLine(
                $"[ACCESS] SMOKE {session.Remote}: replaying the client's own 9b 05 "
                    + $"InventoryWindow/{function} through the real routing — "
                    + $"wire={Convert.ToHexString(bytes).ToLowerInvariant()}");

            replies.AddRange(ZonePacketHandler.HandleZonePacketForTest(session, bytes));
        }

        var opcodes = new List<string>(replies.Count);
        int grants = 0;
        int revokes = 0;

        foreach (byte[] packet in replies)
        {
            byte a = packet.Length > 0 ? packet[0] : (byte)0;
            byte b = packet.Length > 1 ? packet[1] : (byte)0;
            opcodes.Add($"{a:x2}{b:x2}/{packet.Length}");

            if (a != 0xf1) { continue; }

            if (b == 0x01 && MutatorIsZero(packet)) { revokes++; }
            else if (b == 0x01) { grants++; }
            else if (b == 0x02) { revokes++; }
        }

        Console.WriteLine(
            $"[ACCESS] SMOKE <- {replies.Count} packet(s): {string.Join(" ", opcodes)}");

        Console.WriteLine(
            grants == 1 && revokes == (SmokeOpenOnly ? 0 : 1)
                ? "[ACCESS] SMOKE ✅ PASS — one grant on the open the client asked for, and "
                    + (SmokeOpenOnly
                        ? "NO revoke yet (H1Z1_ACCESS_SMOKE=open): the access is deliberately "
                            + "left outstanding so the kotkdrop below has to revoke it"
                        : "one revoke on the close. The client's access-rights UI variable is "
                            + "FALSE again before the drop teleports it, so the HUD rebuild after "
                            + "the forced loading card has no accessed character to draw a Tab "
                            + "panel for")
                : $"[ACCESS] SMOKE ⚠️ FAIL — {grants} grant(s) and {revokes} revoke(s) "
                    + "across one open/close pair; the ledger must be exactly 1 and 1");

        return replies;
    }

    private static readonly bool SmokeEnabled =
        Environment.GetEnvironmentVariable("H1Z1_ACCESS_SMOKE") is { Length: > 0 };

    private static readonly bool SmokeOpenOnly =
        (Environment.GetEnvironmentVariable("H1Z1_ACCESS_SMOKE") ?? string.Empty)
            .Equals("open", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<ulong> SmokeDone = [];

    /// <summary>The client's own <c>9b 05</c>: sub, then three length-prefixed strings.</summary>
    private static byte[] UiEvent(string uiObject, string function)
    {
        var w = new PacketWriter(64);
        w.WriteUInt8(0x9b);
        w.WriteUInt8(0x05);
        w.WriteString(uiObject);
        w.WriteString(function);
        w.WriteString(string.Empty);
        return w.ToArray();
    }

    /// <summary>
    /// <c>--selftest-inventory</c> entry point: builds its own session, runs
    /// <see cref="SelfTestChecks"/> against it and prints the tally in the shape the other
    /// sections use.
    /// </summary>
    internal static void Run()
    {
        Console.WriteLine();
        Console.WriteLine("--- ROUND 35: no unsolicited character access (the chute inventory) ----");

        int checks = 0;

        int failures = SelfTestChecks(
            () =>
            {
                var soe = new SoeSession(
                    new IPEndPoint(IPAddress.Loopback, 35_142),
                    sessionId: 35_142,
                    protocolName: "ExternalGatewayApi_3",
                    SessionParameters.Default,
                    useEncryption: false);

                var character = new PlayerCharacter
                {
                    CharacterId = 0x00c0ffee00000351UL,
                    Name = "r35access",
                };

                var session = new ZoneSession(soe, character);
                session.Match.Reset();
                session.WorldReleased = true;
                session.ClientIsReadyCount = 2;
                return session;
            },
            (ok, what) =>
            {
                checks++;
                Console.WriteLine($"  {(ok ? "✓" : "✗")} {what}");
                return ok ? 0 : 1;
            });

        Console.WriteLine(
            failures == 0
                ? $"[ACCESS] {checks} check(s), all OK"
                : $"[ACCESS] ⚠️ {failures} of {checks} check(s) FAILED");
    }

    /// <summary>The drop burst's access revoke and matched movement release, as
    /// <see cref="ZoneMatchFlow"/> calls it.</summary>
    internal static List<byte[]> DropRevoke(ZoneSession session)
    {
        session.InventoryWindowOpen = false;

        return
        [
            .. ZoneMovement.TransitionInventoryFreeze(
                session, freeze: false, "drop teleport"),
            .. (RevokeAccessBeforeDropTeleport ? Revoke(session, "drop teleport") : []),
        ];
    }

    private static bool Is(byte[] packet, byte a, byte b) =>
        packet.Length > 1 && packet[0] == a && packet[1] == b;

    private static bool IsMovementModifier(byte[] packet) => Is(packet, 0x11, 0x20);

    private static bool IsMovementMultiplier(byte[] packet, float multiplier) =>
        IsMovementModifier(packet)
            && packet.Length == 8
            && BitConverter.ToSingle(packet, 3) == multiplier;

    private static bool MutatorIsZero(byte[] packet) =>
        packet.Length >= 19 && BitConverter.ToUInt64(packet, 11) == 0;

    private static byte[] Sized(byte[] packet, int expected, string what) =>
        packet.Length == expected
            ? packet
            : throw new InvalidOperationException(
                $"{what} must be {expected} B, wrote {packet.Length}");
}
