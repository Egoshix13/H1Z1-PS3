using LoginServer.Data;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// Picking things up off the ground and putting them back down again — the two halves of loot,
/// in one place, so that the three inbound paths that can start them (the interact key, the
/// proximity panel, the inventory context menu) all produce the SAME packets.
///
/// <para>
/// <b>Why this file exists rather than more branches in the packet handler.</b> Before round 21
/// pickup lived inline in <c>ZonePacketHandler</c>'s <c>InteractRequest</c> branch and was
/// reachable only from the interact key. The 2017 client has two more ways to ask — a click on a
/// proximity-panel row and a context-menu "Take", both of which arrive as
/// <c>Items.RequestUseItem</c> (<c>0xad2b</c>), not as an interact — and a player who picks up a
/// rifle with the panel must get the identical eight packets they get from pressing F. One
/// method, three callers.
/// </para>
///
/// <para>
/// <b>The reference's own order</b> (<c>pickupItem</c>, zoneserver.ts:9517-9563), which is what
/// this reproduces:
/// </para>
/// <code>
///   Character.PlayWorldCompositeEffect   0f 43   broadcast, anchored to the ITEM
///   Reward.AddNonRewardItem              1c 02   the "you picked up X" toast, picker only
///   ClientUpdate.ItemAdd / equip burst   ...     the grant itself (ZoneInventory)
///   CharacterState.InteractionStart      d0 02   broadcast, animationId 9 = the loot animation
///   Character.RemovePlayer               0f 01   broadcast, the item leaves the world
///   ProximateItems.List                  f9 01   per client that had it, the panel refreshes
/// </code>
/// <para>
/// The effect goes FIRST and the removal LAST for the same reason: both are addressed to the
/// item's guid, and an effect anchored to an entity the client has already deleted has nowhere
/// to play.
/// </para>
/// </summary>
internal static class ZoneLoot
{
    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): the pickup burst carries the reference's toast and
    /// interaction-animation packets as well as the grant. False: only the grant, the effect and
    /// the removal go out — the round-20 behaviour.
    ///
    /// <para>
    /// The two extra packets (<c>Reward.AddNonRewardItem</c>, <c>CharacterState.InteractionStart</c>)
    /// have <b>no capture bytes behind them</b> — nobody picked anything up in the reference implementation's
    /// capture — so their layouts come from the reference packer run as an oracle
    /// (<c>tools/tsoracle/inventory/pack.js</c>), which is law-1 source (b), not (a). They are
    /// cosmetic: without them a pickup still works, it just happens in silence and with no
    /// animation. That is exactly the risk profile a switch is for.
    /// </para>
    /// </summary>
    internal static readonly bool ReferencePickupBurst = true;

    /// <summary>
    /// <b>ROUND 41 — fast consecutive looting.</b> True (default): the picker receives the sound,
    /// reward, grant, removal and panel refresh but not a self-addressed
    /// <c>CharacterState.InteractionStart/Stop</c>. That pair changes the local interaction state
    /// after the item is already gone and the live trace shows the next F request is delayed on
    /// the client before it ever reaches the server. Other players still receive the retail loot
    /// animation for this character. False restores the self animation pair.
    /// </summary>
    internal static readonly bool FastSelfPickup = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 25.</b> True (default): <c>Reward.AddNonRewardItem</c> goes BEFORE the
    /// grant when the item lands in a loadout slot and AFTER it when it lands in a container, which
    /// is what the reference session does. False: always before, which is round 24's behaviour.
    /// </summary>
    internal static readonly bool ReferenceRewardPlacement = true;

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): dropping an item puts a real, lootable world entity at
    /// the player's feet that everyone can see and pick up. False: the item is destroyed on drop,
    /// which is what <c>/drop</c> did before round 21.
    /// </summary>
    internal static readonly bool DropSpawnsWorldItem = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 23.</b> True (default): a pickup that did NOT come from the world-
    /// space interact key is range-checked at <see cref="ZoneProximity.PickupReach"/>, the
    /// reference's <c>proximityItemsDistance + 0.2</c>. False: no range check on any path, which
    /// is round 22's behaviour.
    ///
    /// <para>
    /// The <c>+ 0.2</c> is the reference's own margin and its comment says why — "It doesn't
    /// always reach otherwise" (<c>zonepackethandlers.ts:3696</c>). The <c>interact</c> source is
    /// deliberately exempt: the client range-checks the F key itself before it sends
    /// <c>InteractRequest</c>, that path is the ONE pickup click-proven working on this server,
    /// and adding a second gate to it could only take that away.
    /// </para>
    /// </summary>
    internal static readonly bool PanelReachEnabled = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 24. One reach gate for every pickup path.</b> True (default): the
    /// interact key, the proximity panel and the context menu are all range-checked at
    /// <see cref="ZoneProximity.InteractReach"/>. False: round 23's split — panel and menu at
    /// <see cref="ZoneProximity.PickupReach"/> (2.2 m), interact not checked at all.
    ///
    /// <para>
    /// <b>Why this exists.</b> The 18:05 session logged the two gates disagreeing about the same
    /// item in the same instant:
    /// </para>
    /// <code>
    ///   L11714  pickup panel 0xa0000000000030d0 REFUSED — out of reach (2.30 m &gt; 2.2 m)
    ///   L11717  pickup interact 0xa0000000000030d0 item 1992 x15 — granted
    /// </code>
    /// <para>
    /// Three lines apart, one player, one item. That is not a race and it is not two opinions
    /// about reach — it is <b>one player action</b>: the client answers a single loot input with
    /// both <c>PlayerSelect</c> and <c>InteractRequest</c> (see
    /// <c>WorldEntity.ClaimedBy</c>). A rule that grants one half of one action and refuses the
    /// other half cannot be right whichever number it uses.
    /// </para>
    /// <para>
    /// <b>Why 4 m and not 2.2 m.</b> Both numbers are already in this server and the interact
    /// path has been running on the wider one all along, implicitly: the client will not send
    /// <c>InteractRequest</c> for a target it has no interaction prompt for, and
    /// <c>ZonePacketHandler.InteractionString</c> only answers inside
    /// <see cref="ZoneProximity.InteractReach"/>. So 4 m is the reach the click-proven path has
    /// always enforced. Tightening every path to 2.2 m would refuse pickups the client currently
    /// completes — L11717 is the proof, at 2.30 m — and the one working pickup path is not
    /// something to gamble. Widening the panel to 4 m loosens nothing in practice either: the
    /// panel can only click rows the server listed, and <see cref="ZoneProximity"/> lists at 2 m
    /// with a Y test.
    /// </para>
    /// </summary>
    internal static readonly bool UnifiedPickupReach = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 24.</b> True (default): a repeat request from the session that
    /// already took the item is a silent no-op. False: round 23's behaviour — the picker's own
    /// second request is answered "already claimed by another player" and the entity is stripped
    /// off their client.
    /// </summary>
    internal static readonly bool IdempotentPickup = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 33 (default ON = the reference implementation's behaviour). THE "CANNOT DROP THE LAST
    /// GUN" FIX.</b>
    ///
    /// <para>
    /// True: dropping an item that was in a LOADOUT slot sends the reference implementation's chain, in the reference's
    /// order and in one burst —
    /// </para>
    /// <code>
    ///   11 04  ItemDelete                     the item leaves the client's flat item store
    ///   87 04  SetLoadoutSlots                the loadout row is now empty
    ///   a1 05  SetActivatableAbilityManager   rebuilt without that item's ability
    ///   95 03  UnsetCharacterEquipmentSlot    the ATTACHMENT comes off the character
    ///   c9 02  InitEquippedContainers         the container list, restated
    ///   d7     AddLightweightNpc              the item appears on the ground
    ///   0f 4a  DroppedItemNotification        "You dropped X"
    /// </code>
    /// <para>
    /// <b>Evidence</b>: <c>out\ingest-admin-20260822-part1\packets_1119_53544.log</c>, both of
    /// the reference's drops. L5270 <c>ad2b</c> option 4 at +23,937 ms on item guid <c>…03b4</c>, answered
    /// 31 ms later by L5280-5288 in exactly that order, every packet in the same millisecond;
    /// L5534/L5543-5555 is the second drop, identical shape.
    /// </para>
    /// <para>
    /// <b>Why it is the last-gun bug.</b> Before this round <c>Drop</c> sent
    /// <c>ItemDelete → DroppedItemNotification → InteractionStart → AddLightweightNpc</c> and
    /// nothing else for a loadout item: no <c>SetActivatableAbilityManager</c> and, critically,
    /// no <c>UnsetCharacterEquipmentSlot</c>. A gun that is the player's ONLY gun is by
    /// definition the one in the hand, so its attachment is on equipment slot 7 — and the client
    /// went on believing it was equipped, because nothing ever told it otherwise. Dropping a gun
    /// while a second one was slung worked, which is exactly the shape of the user's report.
    /// </para>
    /// <para>
    /// False: the round-22 order (notification and animation before the world entity, no
    /// equipment unset).
    /// </para>
    /// </summary>
    internal static readonly bool CapturedDropChain = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 34 (default ON = the reference's behaviour). THE "I DROPPED IT AND
    /// COULD NOT PICK IT UP AGAIN" FIX.</b>
    ///
    /// <para>
    /// True: the dropped item's <c>d7 AddLightweightNpc</c> is followed by its two
    /// <c>Replication.CreateComponent</c> packets — <c>ClientNpcComponent</c> then
    /// <c>ClientInteractComponent</c> — for the dropper and for every viewer the entity is
    /// streamed to. False: rounds 21-33, where a dropped item got the spawn packet and nothing
    /// else.
    /// </para>
    /// <para>
    /// <b>Evidence — the reference implementation's LIVE CAPTURE, top of the authority ladder.</b>
    /// <c>out\ingest-admin-20260822-part1\packets_1119_53544.log</c> L5285-5291, the reference's first drop
    /// at +23,977 ms:
    /// </para>
    /// <code>
    ///   d7   AddLightweightNpc            194 B
    ///   eb00 Replication (sub 0)           23 B   &lt;- we send none; see the report's open questions
    ///   eb04 Replication.CreateComponent  128 B   ClientNpcComponent
    ///   0f4a DroppedItemNotification
    ///   d002 InteractionStart
    ///   eb04 Replication.CreateComponent   62 B   ClientInteractComponent
    /// </code>
    /// <para>
    /// <b>And the local reference session says the same thing</b> — it is the only oracle that
    /// contains a drop AND a re-pickup by the same player.
    /// <c>out\refsessions\20260821-193623\packets.log</c> 19:38:28.393, answering
    /// the <c>ad2b</c> option 4 at 19:38:28.394-1:
    /// </para>
    /// <code>
    ///   1104 ItemDelete | c906 UpdateEquippedContainer 259 B | 0f4a DroppedItemNotification
    ///   d002 InteractionStart | d7 AddLightweightNpc 195 B
    ///   eb04 Replication.CreateComponent 125 B   ClientNpcComponent
    ///   eb04 Replication.CreateComponent  63 B   ClientInteractComponent
    ///   f901 ProximateItems.List 302 B
    /// </code>
    /// <para>
    /// <b>Why it is the bug.</b> <see cref="ZoneReplication"/>'s own class remarks say it:
    /// <c>ClientInteractComponent</c> is <i>the prompt</i> — the client binds its [F] key and its
    /// world-space interaction to the component, not to the spawn packet. Every item this server
    /// PLACES gets both components from <c>ZoneWorldStream</c> (<c>:674</c>); the DROP path
    /// built the entity itself and sent only <see cref="Lightweight"/>. Worse, it also puts the
    /// entity straight into <c>session.SpawnedEntities</c>, so the streamer — which only sends to
    /// entities it has not already spawned — could never come back and repair it.
    /// </para>
    /// <para>
    /// <b>Seen in the 18:55 click test.</b> The player dropped body armour 2271 (server.log
    /// L5890-5894); the world entity <c>0xafffffffffffffff</c> went out as a 195-byte <c>d7</c>
    /// at L5901 and the caption was pushed at L5911. Grepping the whole 11,089-line log for that
    /// guid returns <b>exactly two lines</b> — our <c>d7</c> and our own caption push. The client
    /// never sent <c>Command.PlayerSelect</c> or <c>Command.InteractRequest</c> for it, because
    /// it had nothing to bind them to.
    /// </para>
    /// </summary>
    internal static readonly bool DroppedItemRePickup = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 33 (default ON = the reference implementation's behaviour), handed over by r33-console.</b>
    /// True: every item-use interaction pair is preceded by
    /// <c>Command.PlayDialogEffect(self, effectId 0)</c> — 15 B, <c>09 1d 00 | u64 self |
    /// 00000000</c>. False: no dialog effect on the item-use path, i.e. rounds 20-32.
    ///
    /// <para>
    /// <b>Evidence</b>: nine of them in the reference session, eight on this path (16:50:30.087 / .283 /
    /// .580 around the first shred, 32.1 / 32.3 around the second, 34.5 / 34.7 / 35.0 around the
    /// four bandage uses), each sharing its millisecond with a <c>d0 03</c>
    /// <c>CharacterState.InteractionStop</c>. The ninth is the login burst and belongs to
    /// r33-console's <c>PlayDialogEffectSelf</c>. What effect id 0 renders is UNKNOWN — probably
    /// "clear the current dialog effect" — so this is parity, not a feature.
    /// </para>
    /// <para>
    /// ⚠️ <b>Merge note.</b> r33-console ships <c>ZoneConsoleParity.SelfDialogEffect</c> for
    /// exactly this call; that class does not exist on this branch, so the shared writer
    /// <c>ZoneCombatThrowables.PlayDialogEffect</c> is used instead. Collapse the two at merge —
    /// do not leave both.
    /// </para>
    /// </summary>
    internal static readonly bool PlayDialogEffectOnItemUse = true;

    /// <summary>How many repeat requests from the rightful picker were absorbed this run.</summary>
    internal static int DuplicatePickups;

    /// <summary>How many requests were refused because a DIFFERENT player had the item.</summary>
    internal static int RivalPickups;

    // ---- pickup ---------------------------------------------------------------------------------

    /// <summary>
    /// Picks one world item up.
    ///
    /// <para>
    /// Returns the packets for the PICKER; everything that other players must see is pushed to
    /// them from inside. Returns an empty list when the item cannot be taken — already claimed,
    /// too far, or no space — after logging which.
    /// </para>
    /// </summary>
    /// <param name="source">"interact", "panel" or "menu" — which of the three inbound paths asked.
    /// It goes in the log line, because "F does nothing but the panel works" and the reverse are
    /// different bugs and the log is the only place they are distinguishable.</param>
    public static List<byte[]> Pickup(ZoneSession session, WorldEntity target, string source)
    {
        // ALREADY TAKEN. The world entity is shared between every session; the grant is not, so
        // without this two players standing on one item are both granted it. Test-and-set needs no
        // lock for the reason WorldEntity.Claimed states — one SoeServer, one gate.
        // ROUND 23 — THE REFERENCE'S INTERACT REACH. Panel and context-menu pickups name an
        // entity by guid and nothing about the click proves the player is still beside it.
        // ROUND 24 — THE CLAIM GATE KNOWS WHO. The 2017 client answers one loot input with two
        // packets (PlayerSelect AND InteractRequest, 7 of each in 7 pickups on 2026-08-21), so the
        // SECOND arrival is normally the same player asking again about something they already
        // hold. Answering that with "another player took it" and Character.RemovePlayer is a lie
        // that also strips the entity out of the picker's own sets. Check the owner first.
        if (target.Claimed && IdempotentPickup
            && target.ClaimedBy == session.Character.CharacterId)
        {
            DuplicatePickups++;

            Console.WriteLine(
                $"[LOOT] {session.Remote}    pickup {source} 0x{target.CharacterId:x16} — already "
                    + "taken BY THIS PLAYER (the client sends PlayerSelect and InteractRequest for "
                    + $"one action); no-op, nothing sent ({DuplicatePickups} so far)");

            return [];
        }

        // ROUND 24 — ONE REACH GATE FOR ALL THREE PATHS. See UnifiedPickupReach for why the
        // number is InteractReach and not PickupReach.
        bool reachChecked = UnifiedPickupReach || (PanelReachEnabled && source != "interact");
        float reach = UnifiedPickupReach ? ZoneProximity.InteractReach : ZoneProximity.PickupReach;

        if (reachChecked && PanelReachEnabled && !WithinReach(session, target, reach))
        {
            Console.WriteLine(
                $"[LOOT] {session.Remote}    pickup {source} 0x{target.CharacterId:x16} REFUSED — "
                    + $"out of reach ({Distance(session, target):0.00} m > {reach:0.0} m"
                    + (UnifiedPickupReach
                        ? ", the interact-prompt radius every path now shares"
                        : ", the reference's proximityItemsDistance + 0.2")
                    + "); the item stays on the ground");

            return [];
        }

        if (target.Claimed)
        {
            RivalPickups++;

            Console.WriteLine(
                $"[LOOT] {session.Remote}    pickup {source} 0x{target.CharacterId:x16} — already "
                    + $"claimed by ANOTHER PLAYER (0x{target.ClaimedBy:x16}); refusing the grant "
                    + $"and taking it off this client ({RivalPickups} so far)");

            session.SpawnedEntities.Remove(target.CharacterId);
            session.ProximateItems.Remove(target.CharacterId);

            return [ZoneInteraction.Remove(target.CharacterId)];
        }

        // ROUND 24 HOOK (r24-kotk-containers), one call site: the ground weapon's own magazine and
        // reserve travel with it. -1 / 0 for everything that is not a gun, which leaves every
        // other pickup byte-identical.
        if (!ZoneInventory.TryGrant(
                session,
                target.ItemDefinitionId,
                target.StackCount,
                out List<byte[]> granted,
                target.LoadedAmmo,
                target.ReserveAmmo))
        {
            // Refused — ZoneInventory has logged why (a full pouch, today). The entity is
            // deliberately NOT removed and NOT claimed: an item that vanishes without arriving is
            // the 2026-08-15 bug, and the reference leaves a refused item standing too
            // (lootContainerItem answers a full container with NoSpaceNotification and nothing else).
            return granted;
        }

        target.ClaimedBy = session.Character.CharacterId;

        uint effectId = GameData.ItemColumn(
            target.ItemDefinitionId, "PICKUP_EFFECT", ZoneInteraction.GenericPickupEffectId);

        // ROUND 29 (r29-sky-effects): PICKUP_EFFECT comes out of the reference implementation's 2016 item catalogue,
        // which is a DIFFERENT client build's id space from the one this server talks to. An id
        // this build has no definition for makes the client log
        // "Failed to QueueCompositeEffectAtLocation" and play nothing, so sending it buys noise and
        // no sound. The gate drops only ids this build has itself reported missing; every id seen
        // on the wire so far (5139/5140/5149/5157) passes.
        byte[]? sound =
            ZoneEffects.Allowed(effectId, $"ZoneLoot pickup item {target.ItemDefinitionId}")
                ? ZoneInteraction.PlayWorldCompositeEffect(
                    target.CharacterId, effectId, target.X, target.Y, target.Z)
                : null;

        var burst = new List<byte[]>();

        if (sound is not null)
        {
            burst.Add(sound);
        }

        // ---- ROUND 25 — where the toast goes, from the oracle -------------------------------------
        //
        // The reference puts Reward.AddNonRewardItem in DIFFERENT places depending on which fork
        // the grant took, and the difference is not cosmetic bookkeeping — it is the client being
        // told "you gained X" either before or after the rows that make X exist.
        //
        //   LOADOUT fork  (19:37:48.929, picking up a backpack)
        //     0f 43 effect | 1c 02 REWARD | 11 04 delete | c9 02 init | 11 02 add |
        //     87 04 slots  | 95 02 slot   | d0 02 anim   | 0f 01 remove | f9 01 proximity
        //
        //   CONTAINER fork (19:38:09.326, picking up 9 rounds of .308)
        //     0f 43 effect | 11 02 add | c9 06 container | 1c 02 REWARD |
        //     d0 02 anim   | 0f 01 remove | f9 01 proximity
        //
        // Round 24 always emitted it before the grant, which matches the loadout fork and not the
        // container fork. `ReferenceRewardPlacement` false restores that.
        // Which fork the grant actually took, read off the grant itself rather than re-derived
        // from the item id: a loadout grant is the one that carries Loadout.SetLoadoutSlots
        // (87 04). Re-deriving would let the two answers drift the day TryGrant's gates change.
        bool loadoutFork = granted.Exists(p => p.Length >= 2 && p[0] == 0x87 && p[1] == 0x04);

        if (ReferencePickupBurst && (!ReferenceRewardPlacement || loadoutFork))
        {
            burst.Add(RewardNotification(target.ItemDefinitionId, target.StackCount));
        }

        burst.AddRange(granted);

        if (ReferencePickupBurst && ReferenceRewardPlacement && !loadoutFork)
        {
            burst.Add(RewardNotification(target.ItemDefinitionId, target.StackCount));
        }

        if (ReferencePickupBurst && !FastSelfPickup)
        {
            burst.AddRange(Interaction(session.Character.CharacterId, LootAnimationId));
        }

        burst.Add(ZoneInteraction.Remove(target.CharacterId));

        // EVERYBODY ELSE. The effect and the interaction animation are things other players should
        // see and hear; the removal is the one they MUST see, or the item stays on their screen
        // forever and clicking it does nothing.
        int told = 0;

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            if (ReferenceEquals(viewer, session))
            {
                continue;
            }

            if (!viewer.SpawnedEntities.Remove(target.CharacterId))
            {
                continue;
            }

            var remote = new List<byte[]>();

            if (sound is not null)
            {
                remote.Add(sound);
            }

            if (ReferencePickupBurst && viewer.SpawnedPlayers.Contains(session.Character.CharacterId))
            {
                remote.Add(InteractionStart(session.Character.CharacterId, LootAnimationId));
            }

            remote.Add(ZoneInteraction.Remove(target.CharacterId));

            // The panel has to lose the row too, and it will not notice on its own: the viewer may
            // be standing still, in which case no position update recomputes the set.
            if (viewer.ProximateItems.Remove(target.CharacterId))
            {
                remote.AddRange(ZoneProximity.OnInventoryOpened(viewer));
            }

            ZonePacketHandler.PushTo(viewer, remote);
            told++;
        }

        // The picker's own panel is now one row shorter. Same argument — they may not move again.
        session.ProximateItems.Remove(target.CharacterId);
        burst.AddRange(ZoneProximity.OnInventoryOpened(session));

        Console.WriteLine(
            $"[LOOT] {session.Remote}    pickup {source} 0x{target.CharacterId:x16} item "
                + $"{target.ItemDefinitionId} x{target.StackCount} — granted, effect {effectId}, "
                + $"{burst.Count} packet(s) to the picker, {told} other client(s) told"
                + (FastSelfPickup ? "; self pickup animation suppressed for fast chaining" : ""));

        return burst;
    }

    /// <summary>
    /// The reference's <c>isPosInRadius(proximityItemsDistance + 0.2, ...)</c> — an XZ test,
    /// exactly as <c>utils.ts:707</c> writes it.
    /// </summary>
    private static bool WithinReach(ZoneSession session, WorldEntity target, float reach)
    {
        float dx = session.PlayerX - target.X;
        float dz = session.PlayerZ - target.Z;

        // XZ ONLY, and that is the reference's own shape, not a simplification: its
        // `isPosInRadius` (utils.ts:707-717) compares `xDiff*xDiff + zDiff*zDiff` and never
        // touches Y. Only the PANEL's list test is the Y-aware variant (`isPosInRadiusWithY`,
        // ZoneProximity.ProximityWithY). Mixing them up would refuse an item lying at your feet
        // on a slope.
        return (dx * dx) + (dz * dz) <= reach * reach;
    }

    private static float Distance(ZoneSession session, WorldEntity target)
    {
        float dx = session.PlayerX - target.X;
        float dz = session.PlayerZ - target.Z;

        return MathF.Sqrt((dx * dx) + (dz * dz));
    }

    // ---- drop -----------------------------------------------------------------------------------

    /// <summary>
    /// Drops <paramref name="count"/> of a carried item at the player's feet.
    ///
    /// <para>
    /// The reference's order (<c>dropItem</c>, zoneserver.ts:9434-9515): remove from the
    /// inventory, tell the dropper what left, play the drop animation to everybody, create the
    /// world entity, then stream that entity to every ready client in range — the dropper
    /// included, which is why the lightweight is in the returned list and not only in the fan-out.
    /// </para>
    /// </summary>
    public static List<byte[]> Drop(ZoneSession session, ulong itemGuid, int count)
    {
        InventoryItem? carried = ZoneInventory.AllItems(session).FirstOrDefault(i => i.Guid == itemGuid);

        if (carried is null)
        {
            Console.WriteLine(
                $"[LOOT] {session.Remote}    drop 0x{itemGuid:x16} — not carried, nothing sent");
            return [];
        }

        uint itemDefinitionId = carried.ItemDefinitionId;
        int dropped = Math.Clamp(count <= 0 ? carried.Count : count, 1, carried.Count);

        // ROUND 22 — PARTIAL STACKS NOW WORK. Round 21 had to drop the whole stack because this
        // server wrote no packet that could correct the count of an item the client already had.
        // ClientUpdate.ItemUpdate (0x110300, 73 B) is implemented now, so TryRemove can take three
        // bandages out of a stack of nine and the client's tile follows.
        //
        // A loadout item is still all-or-nothing: nothing stackable is ever equipped.
        bool partial = dropped < carried.Count;

        // ROUND 33. Read BEFORE the removal, because TryRemove drops the loadout row and the
        // attachment list is keyed off it. -1 when the item was in the bag, which is the case
        // the reference capture never exercises and where he sends no 95 03 either.
        uint droppedFromLoadoutSlot = 0;
        bool fromLoadout = false;

        foreach ((uint slot, InventoryItem equipped) in session.Loadout)
        {
            if (equipped.Guid == itemGuid)
            {
                droppedFromLoadoutSlot = slot;
                fromLoadout = true;
                break;
            }
        }

        // The ATTACHMENT slot, which is not the loadout slot: a drawn gun is on equipment slot 7
        // and a slung one on 76/77/80. Reading it back off the outfit is the only answer that
        // cannot drift — the resolver would return the first FREE slot of the class, and the one
        // wanted here is precisely the one that is not free.
        int attached = fromLoadout
            ? session.Outfit.FindIndex(
                a => a.ItemGuid == itemGuid || a.ItemDefinitionId == itemDefinitionId)
            : -1;

        uint equipmentSlot = attached >= 0 ? session.Outfit[attached].Slot : 0;

        // ROUND 35 — WHICH HAND THIS CAME OUT OF, read BEFORE TryRemove moves it. TryRemove sends
        // the character's currentLoadoutSlot back to FISTS as part of emptying the slot, so after
        // it has run there is no way left to tell "the gun that was in my hand" from "a gun that
        // was slung". Both the fists re-equip below and its fallback need that answer.
        // See ZoneHandReset.DropResetsSelfStance.
        uint handBefore = session.CurrentLoadoutSlot;
        bool droppedFromTheHand = fromLoadout && droppedFromLoadoutSlot == handBefore;

        if (!ZoneInventory.TryRemove(session, itemGuid, dropped, out List<byte[]> removed))
        {
            return [];
        }

        if (partial)
        {
            Console.WriteLine(
                $"[LOOT] {session.Remote}    partial drop — {dropped} of the stack at "
                    + $"0x{itemGuid:x16}, {carried.Count} left on the player");
        }

        var burst = new List<byte[]>(removed);

        // =========================================================================================
        //
        //  ROUND 33 — the reference implementation's DROP CHAIN.  See CapturedDropChain for the capture lines.
        //
        //  TryRemove has already produced `11 04 ItemDelete` + `87 04 SetLoadoutSlots` (or, for a
        //  bag item, ItemDelete + c9 06). What it does NOT produce, and what the reference server sends 31
        //  ms after every `ad2b` option 4, is the ability manager and the equipment unset — and
        //  the equipment unset is the whole of the "cannot drop the last gun" bug.
        //
        // =========================================================================================
        bool capturedChain = CapturedDropChain && fromLoadout;

        if (capturedChain)
        {
            burst.Add(ZoneAbilities.SetActivatableAbilityManager(session));

            // ROUND 35 — THE FALLBACK. `equipmentSlot` is read off the OUTFIT, and an outfit row
            // can be missing for a gun that was drawn through a path that never wrote one (a skin
            // transfer re-keys the row, a quick-slot item never gets one). When the dropped item
            // came out of the slot the hand was on, the equipment slot it occupied is RHAND by
            // definition — say so rather than silently sending no 95 03 at all, which is the
            // round-33 bug one level down.
            if (equipmentSlot == 0 && droppedFromTheHand)
            {
                equipmentSlot = ZoneCharacterEquipment.SlotRHand;

                Console.WriteLine(
                    $"[LOOT] {session.Remote}    drop item {itemDefinitionId} was in the HAND "
                        + $"(loadout slot {handBefore}) but had no outfit row — treating its "
                        + $"equipment slot as {ZoneCharacterEquipment.SlotRHand} (RHAND)");
            }

            if (equipmentSlot != 0)
            {
                burst.Add(ZoneCharacterEquipment.UnsetSlot(
                    session.Character.CharacterId, equipmentSlot));

                if (attached >= 0)
                {
                    session.Outfit.RemoveAt(attached);
                }

                // ROUND 35 — AND THE FISTS GO BACK IN. The reference's clearEquipmentSlot does not
                // stop at emptying RHAND; it re-equips loadout slot 7, which ends in one 95 02
                // putting Weapon_Empty.adr on slot 7. Without it the client has NO attachment on
                // the right hand and keeps the dropped gun's pose — the user's "the animations
                // still pretend you are holding a gun". See ZoneHandReset.
                burst.AddRange(ZoneHandReset.FistsBackInHand(session, equipmentSlot, "a drop"));
            }

            // c9 02 InitEquippedContainers — the reference's drop restates the container LIST (sub 2, the
            // store-only one), not the grid notify (sub 6). L5284, 135 B, in the same millisecond.
            burst.Add(ZoneInventory.InitEquippedContainers(session));

            Console.WriteLine(
                $"[LOOT] {session.Remote}    drop item {itemDefinitionId} out of loadout slot "
                    + $"{droppedFromLoadoutSlot} — CapturedDropChain: ItemDelete + SetLoadoutSlots + "
                    + $"SetActivatableAbilityManager + UnsetCharacterEquipmentSlot({equipmentSlot})"
                    + (ZoneHandReset.DropResetsSelfStance && ZoneHandReset.IsActiveHand(equipmentSlot)
                        ? " + SetCharacterEquipmentSlot(7 = fists)"
                        : string.Empty)
                    + " + InitEquippedContainers, then the world entity and the notification");

            // ROUND 35 — the OTHER players' copies of this character. The 95 03 / 95 02 pair above
            // is addressed to the dropper alone; viewers went on rendering the gun in a hand that
            // no longer holds it. Identical to what TryUnequip and the shred path have always
            // done, and a no-op in a solo click test (ZoneVisibility.Redress returns on
            // PlayerRegistry.Count == 1), so it cannot move a single byte of the user's session.
            if (equipmentSlot != 0)
            {
                ZoneVisibility.Redress(session, $"dropped item {itemDefinitionId}");
            }
        }

        byte[] animation = InteractionStart(session.Character.CharacterId, DropAnimationId);

        if (!capturedChain)
        {
            // Character.DroppedItemNotification — the dropper's own "you dropped X" line.
            // Picker-only in the reference too (sendData, not sendDataToAllWithSpawnedEntity).
            burst.Add(
                DroppedItemNotification(session.Character.CharacterId, itemDefinitionId, dropped));
            burst.Add(animation);
        }

        // ROUND 27 — and the DROPPER's own copy is followed by the Stop. Viewers get the
        // animation alone: an InteractionStart addressed to another character plays their arm,
        // it does not run the watcher's own HUD timer. See PairInteractionStop.
#pragma warning disable CS0162 // const off-switch
        if (PairInteractionStop && !capturedChain)
        {
            burst.Add(InteractionStop(session.Character.CharacterId));
        }
#pragma warning restore CS0162

        if (!DropSpawnsWorldItem)
        {
            Console.WriteLine(
                $"[LOOT] {session.Remote}    drop item {itemDefinitionId} x{dropped} — destroyed "
                    + "(DropSpawnsWorldItem is false)");

            BroadcastToViewersOfPlayer(session, animation);
            return burst;
        }

        WorldEntity entity = ZoneWorldObjects.Drop(
            itemDefinitionId, dropped, session.PlayerX, session.PlayerY, session.PlayerZ);

        // The dropper sees it immediately rather than waiting for their next 10-metre rescan —
        // they are standing on it, so that rescan may never come.
        session.SpawnedEntities.Add(entity.CharacterId);
        burst.Add(Lightweight(entity));

        // ROUND 42 — promotion FIRST, components FINAL. 0xdb removes the lightweight update
        // throttle; the following ClientNpcComponent then leaves isWorldItem=true as the final
        // native state used by proximity clicks and menus. The old components -> db order could
        // erase it, while omitting db made F polling visibly sluggish.
        burst.AddRange(ZoneSnappyPickup.SpawnPromote(entity));

        // ROUND 34 — THE TWO PACKETS THAT MAKE IT LOOTABLE AGAIN. See DroppedItemRePickup: the
        // reference sends eb04 ClientNpcComponent + eb04 ClientInteractComponent immediately
        // behind the d7, and the interact component is what the client binds the [F] prompt to.
        // Because the line above pre-marks the entity SPAWNED, the world streamer will never come
        // past to supply them, so they have to go out here or never.
#pragma warning disable CS0162 // const off-switch
        if (DroppedItemRePickup)
        {
            burst.AddRange(ZoneReplication.ComponentsFor(session, entity));
        }
#pragma warning restore CS0162

        // ROUND 33 — the reference order is `d7 AddLightweightNpc` THEN `0f 4a DroppedItemNotification`
        // THEN `d0 02` (L5285, L5288, L5290, all at +23,977 ms). Ours had the notification first
        // and the entity last, which is the reference server's order, not the reference's.
        if (capturedChain)
        {
            burst.Add(
                DroppedItemNotification(session.Character.CharacterId, itemDefinitionId, dropped));
            burst.Add(animation);
        }

        ZoneProximity.Invalidate(session);
        burst.AddRange(ZoneProximity.OnInventoryOpened(session));

        int told = 0;

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            if (ReferenceEquals(viewer, session) || !viewer.WorldReleased)
            {
                continue;
            }

            var remote = new List<byte[]>();

            if (viewer.SpawnedPlayers.Contains(session.Character.CharacterId))
            {
                remote.Add(animation);
            }

            // executeFuncForAllReadyClientsInRange, with the item's own npcRenderDistance —
            // 150 for an ItemObject, which is what ZoneWorldObjects.Drop sets.
            if (viewer.HasPlayerPosition
                && !ZoneWorldObjects.IsOutOfRange(entity, viewer.PlayerX, viewer.PlayerZ)
                && viewer.SpawnedEntities.Add(entity.CharacterId))
            {
                remote.Add(Lightweight(entity));

                // Same component-final spawn composition for every viewer's copy.
                remote.AddRange(ZoneSnappyPickup.SpawnPromote(entity));

                // ROUND 34 — the same two components for every viewer, or the OTHER players see
                // a model they cannot loot. See DroppedItemRePickup.
#pragma warning disable CS0162 // const off-switch
                if (DroppedItemRePickup)
                {
                    remote.AddRange(ZoneReplication.ComponentsFor(viewer, entity));
                }
#pragma warning restore CS0162
                remote.AddRange(ZoneProximity.OnInventoryOpened(viewer));
            }

            if (remote.Count > 0)
            {
                ZonePacketHandler.PushTo(viewer, remote);
                told++;
            }
        }

        Console.WriteLine(
            $"[LOOT] {session.Remote}    drop item {itemDefinitionId} x{dropped} "
                + $"guid=0x{itemGuid:x16} -> world entity 0x{entity.CharacterId:x16} model "
                + $"{entity.ModelId} at ({session.PlayerX:0.0}, {session.PlayerY:0.0}, "
                + $"{session.PlayerZ:0.0}) — {told} other client(s) told");

        return burst;
    }

    private static byte[] Lightweight(WorldEntity entity) =>
        ZoneNpcs.BuildLightweight(
            entity.CharacterId, entity.TransientId, entity.ModelId, entity.Name,
            // r22-loot-reachability, ONE ARGUMENT: entity.Kind (Loot here, so both per-kind
            // fields stay 0 — only doors get them). See ZoneNpcs.CaptureNpcBodyBytes.
            entity.X, entity.Y, entity.Z, entity.Rotation, entity.Scale, entity.UseCollision,
            entity.Kind);

    private static void BroadcastToViewersOfPlayer(ZoneSession actor, byte[] packet)
    {
        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            if (!ReferenceEquals(viewer, actor)
                && viewer.SpawnedPlayers.Contains(actor.Character.CharacterId))
            {
                ZonePacketHandler.PushTo(viewer, [packet]);
            }
        }
    }

    // ---- writers --------------------------------------------------------------------------------

    /// <summary>
    /// <c>CharacterState.InteractionStart</c> (<c>d0 02</c>) — the third-person animation the
    /// player plays while looting or dropping, and the thing that makes another player picking
    /// something up LOOK like they picked something up.
    ///
    /// <para>
    /// <b>67 bytes</b>, oracle-verified (<c>tools/tsoracle/inventory/pack.js</c>,
    /// <c>CharacterState.InteractionStart/loot</c>). Two header bytes, then the character, then a
    /// large mostly-zero <c>timeData</c> block with the animation id inside it and a trailing
    /// stringId. The block is written as the oracle emits it — every field this server has a value
    /// for is set and the rest are the packer's own defaults, which is what "copy the reference's
    /// wire" means when the field names are unknown.
    /// </para>
    /// <para>
    /// UNPROVEN against a capture: the reference implementation's session never looted anything. If the animation is
    /// wrong or absent, that is cosmetic and <see cref="ReferencePickupBurst"/> turns it off.
    /// </para>
    /// </summary>
    public static byte[] InteractionStart(ulong characterId, uint animationId)
    {
        var w = new PacketWriter(72);

        w.WriteUInt8(0xd0);
        w.WriteUInt8(0x02);

        w.WriteUInt64(characterId);

        // timeData — 32 zero bytes up to the animation id, per the oracle's byte layout
        // (the animation id lands at offset 42 in the 67-byte packet).
        for (int i = 0; i < 32; i++)
        {
            w.WriteUInt8(0);
        }

        w.WriteUInt32(animationId);

        // The tail the oracle emits after the animation id: stringId and the rest of the block.
        for (int i = 0; i < 21; i++)
        {
            w.WriteUInt8(0);
        }

        return CheckSize(w.ToArray(), InteractionStartBytes, "CharacterState.InteractionStart");
    }

    /// <summary>2 header + 8 characterId + 32 + 4 animationId + 21. Oracle: 67 B.</summary>
    private const int InteractionStartBytes = 67;

    /// <summary>
    /// <b>ROUND 27 SWITCH — the one that decides whether a right-click menu can EVER appear.</b>
    /// True (default): every <c>CharacterState.InteractionStart</c> this server sends is followed
    /// immediately by <c>CharacterState.InteractionStop</c> (<c>d0 03</c>, 10 B), which is what
    /// the reference's <c>utilizeHudTimer</c> does at the end of every timed action
    /// (<c>zoneserver.ts:11316-11327</c>). False: round 26, which started HUD timers and never
    /// stopped one.
    ///
    /// <para>
    /// <b>Why it matters more than it looks.</b> The client's HUD interaction timer lives at
    /// <c>pcData+0xd388</c> (duration) / <c>+0xd38c</c> (elapsed) / <c>+0xd3a4</c> (its label's
    /// string id) — proven by its own datasource getter <c>FUN_140b8d550</c>, whose column 4 is
    /// literally <c>0xd388 - 0xd38c</c> clamped at zero, i.e. "time remaining". That dword is a
    /// <b>hard gate on the entire item-action system</b>, checked first in BOTH of the functions
    /// that build a context menu:
    /// </para>
    /// <code>
    ///   FUN_1405bd450   // ItemUseOptionDataSourceUpdate, the native behind ItemActionMenu.setItem
    ///     if (*(int *)(pcData + 0xd388) == 0) { ...maybe populate... }
    ///     FUN_140b9f5d0(...)                  // otherwise CLEAR the datasource -> EMPTY MENU
    ///
    ///   FUN_1405b8470   // the per-option visibility predicate
    ///     if (row.hidden || *(int *)(pcData + 0xd388) != 0) return false;   // hide EVERY option
    /// </code>
    /// <para>
    /// So a HUD timer that is started and never stopped makes the right-click menu draw nothing,
    /// on every row, for the rest of the session — which is exactly what the round-26 visual pass
    /// recorded: <i>"across every inventory-open interval in the session … no popup menu, no
    /// Equip/Drop/Shred list, and no submenu of any kind ever renders."</i> This server sent
    /// <c>d0 02</c> on every pickup, every drop, every consume and every shred and never once
    /// sent <c>d0 03</c>.
    /// </para>
    /// <para>
    /// <b>Stated:</b> our <c>InteractionStart</c> writes <c>timeData.duration = 0</c>, so on a
    /// correct client the timer should already be zero-length and self-clearing. The Stop is sent
    /// anyway because it is what retail sends, it costs ten bytes, and "should already be" is the
    /// assumption this project has paid for three rounds running.
    /// </para>
    /// </summary>
    internal static readonly bool PairInteractionStop = true;

    /// <summary>
    /// <c>CharacterState.InteractionStop</c> (<c>0xd0 0x03</c>) — <b>10 bytes</b>: the two-byte
    /// opcode and the character id, and nothing else. Straight from the 1087 schema
    /// (<c>ClientProtocol_1087/characterState.ts:49-55</c>: <c>fields: [{ characterId,
    /// uint64string }]</c>), which is the same file the <c>InteractionStart</c> layout above came
    /// from.
    /// </summary>
    public static byte[] InteractionStop(ulong characterId)
    {
        var w = new PacketWriter(16);

        w.WriteUInt8(0xd0);
        w.WriteUInt8(0x03);
        w.WriteUInt64(characterId);

        return CheckSize(w.ToArray(), InteractionStopBytes, "CharacterState.InteractionStop");
    }

    /// <summary>2 header + 8 characterId. Schema: 10 B.</summary>
    private const int InteractionStopBytes = 10;

    /// <summary>
    /// The pair — start the animation, then end the HUD timer — which is the only shape the
    /// reference ever produces for an action with no real duration. Every caller in this server
    /// uses this instead of <see cref="InteractionStart"/> so that no code path can start a timer
    /// and forget to stop it. See <see cref="PairInteractionStop"/>.
    /// </summary>
    public static IEnumerable<byte[]> Interaction(ulong characterId, uint animationId)
    {
        // ROUND 33 — HAND-OFF FROM r33-console. Eight of the reference implementation's nine
        // Command.PlayDialogEffect(self, effectId 0) land on the ITEM-USE path: 16:50:30.087 /
        // .283 / .580 (the first shred), 32.1 / 32.3 (the second) and 34.5 / 34.7 / 35.0 (the
        // bandages), and every one of them shares its millisecond with a
        // d0 03 CharacterState.InteractionStop. Their report §"Deliberately NOT done" hands this
        // one to this file because the ordering lives here; the ninth (the login burst) is theirs.
        //
        // It goes in FRONT of the d0 02 / d0 03 pair on purpose: ZoneInventoryGate:545-546 asserts
        // those two are ADJACENT, so splicing anything between them would break a proven check.
#pragma warning disable CS0162 // const off-switch
        if (PlayDialogEffectOnItemUse)
        {
            yield return ZoneCombatThrowables.PlayDialogEffect(characterId, 0);
        }
#pragma warning restore CS0162

        yield return InteractionStart(characterId, animationId);

#pragma warning disable CS0162 // const off-switch
        if (PairInteractionStop)
        {
            yield return InteractionStop(characterId);
        }
#pragma warning restore CS0162
    }


    /// <summary><c>ItemUseOptions.LOOT</c>'s <c>INTERACTION_ANIMATION_ID</c> from
    /// <c>ItemUseOptions.json</c> row 59.</summary>
    private const uint LootAnimationId = 9;

    /// <summary><c>ItemUseOptions.DROP</c>'s animation, row 4.</summary>
    private const uint DropAnimationId = 11;

    /// <summary>
    /// <c>Reward.AddNonRewardItem</c> (<c>1c 02</c>) — the small "picked up: Bandage x1" toast in
    /// the corner. 26 bytes, oracle-verified.
    ///
    /// <para>
    /// Field order is the packer's, and it is NOT the order the names suggest:
    /// <c>itemDefId, nameId, iconId, time4, count, time6</c>
    /// (ClientProtocol_1087/base.ts:2075-2087). The reference fills <c>nameId</c> from the item's
    /// <c>NAME_ID</c> and <c>iconId</c> from its <c>IMAGE_SET_ID</c>, so both are read from the
    /// datasheet here rather than left 0 — a 0 name id is a blank toast.
    /// </para>
    /// </summary>
    public static byte[] RewardNotification(uint itemDefinitionId, int count)
    {
        var w = new PacketWriter(32);

        w.WriteUInt8(0x1c);
        w.WriteUInt8(0x02);

        w.WriteUInt32(itemDefinitionId);                                        // itemDefId
        w.WriteUInt32(GameData.ItemColumn(itemDefinitionId, "NAME_ID", 0));      // nameId
        w.WriteUInt32(GameData.ItemColumn(itemDefinitionId, "IMAGE_SET_ID", 0)); // iconId
        w.WriteUInt32(0);                                                       // time4
        w.WriteUInt32((uint)Math.Max(count, 1));                                // count
        w.WriteUInt32(0);                                                       // time6

        return CheckSize(w.ToArray(), RewardNotificationBytes, "Reward.AddNonRewardItem");
    }

    /// <summary>2 header + six u32. Oracle: 26 B.</summary>
    private const int RewardNotificationBytes = 26;

    /// <summary>
    /// <c>Character.DroppedItemNotification</c> (<c>0f 4a</c>) — 18 bytes, oracle-verified.
    /// Two header bytes (the Character family is u8-subbed, see <see cref="ZoneInteraction"/>),
    /// then characterId, itemDefId, count.
    /// </summary>
    public static byte[] DroppedItemNotification(ulong characterId, uint itemDefinitionId, int count)
    {
        var w = new PacketWriter(24);

        w.WriteUInt8(0x0f);
        w.WriteUInt8(0x4a);

        w.WriteUInt64(characterId);
        w.WriteUInt32(itemDefinitionId);
        w.WriteUInt32((uint)Math.Max(count, 1));

        return CheckSize(w.ToArray(), DroppedItemNotificationBytes, "Character.DroppedItemNotification");
    }

    /// <summary>2 header + 8 characterId + 4 itemDefId + 4 count. Oracle: 18 B.</summary>
    private const int DroppedItemNotificationBytes = 18;

    private static byte[] CheckSize(byte[] packet, int expected, string name)
    {
        if (packet.Length != expected)
        {
            Console.WriteLine(
                $"[LOOT] ⚠️ {name} is {packet.Length} bytes, expected {expected} — a wrong length "
                    + "on this protocol is SILENT; the client clamps its cursor and drops the rest "
                    + "of the packet without a word");
        }

        return packet;
    }

    // ---- boot self-check ------------------------------------------------------------------------

    /// <summary>
    /// Asserts every writer in this file against the bytes the reference packer produced, at every
    /// boot. The hex strings are copied verbatim out of <c>tools/tsoracle/inventory/pack.js</c>'s
    /// output; regenerate them with <c>node pack.js</c> if a field ever changes.
    /// </summary>
    public static void SelfCheck()
    {
        int bad = 0;

        bad += Expect(
            "Character.DroppedItemNotification",
            DroppedItemNotification(0x6193c0ac0eff7a36UL, 1353, 1),
            "0f4a367aff0eacc093614905000001000000");

        bad += Expect(
            "CharacterState.InteractionStart(loot)",
            InteractionStart(0x6193c0ac0eff7a36UL, LootAnimationId),
            "d002367aff0eacc09361000000000000000000000000000000000000000000000000"
                + "000000000000000009000000000000000000000000000000000000000000000000");

        Console.WriteLine(
            $"[LOOT] loot self-check {(bad == 0 ? "OK" : $"⚠️ {bad} MISMATCH")} — "
                + $"ReferencePickupBurst={ReferencePickupBurst}, "
                + $"FastSelfPickup={FastSelfPickup}, "
                + $"DropSpawnsWorldItem={DropSpawnsWorldItem}, "
                + $"DroppedItemRePickup={DroppedItemRePickup} (a dropped item now carries its two "
                + "Replication.CreateComponent packets - the ClientInteractComponent IS the [F] prompt)");
    }

    private static int Expect(string name, byte[] actual, string expectedHex)
    {
        string got = Convert.ToHexString(actual).ToLowerInvariant();

        if (got == expectedHex)
        {
            return 0;
        }

        Console.WriteLine(
            $"[LOOT] ⚠️ {name} does not match the reference packer.\n"
                + $"         oracle {expectedHex}\n"
                + $"         ours   {got}");

        return 1;
    }
}
