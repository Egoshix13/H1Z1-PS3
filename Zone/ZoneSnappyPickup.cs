namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 39 (r39-pickup) — "Looting can sometimes be hard, it's not snappy — I want to be able
/// to instantly pick up an item."</b>
///
/// <para>
/// <b>What was measured first, and why the fix is not on the server's reply path.</b> Every
/// server-side leg of a pickup was already inline and sub-millisecond before this round:
/// <c>Command.InteractionString</c> is answered in the packet handler and flushed on the same
/// datagram; <c>Command.PlayerSelect</c> / <c>InteractRequest</c> go straight to
/// <see cref="ZoneLoot.Pickup"/> with no cast, no busy time (<c>ItemUseOptions</c> row 59
/// <c>LootItem</c> carries <c>BUSY_MSEC 0</c>, and the server imposes none), and the proximity
/// panel is rebuilt on EVERY position update (<see cref="ZoneProximity.OnPositionUpdate"/>), not
/// on the 100 ms streaming sweep. The TS-1087 reference session
/// (<c>out\refsessions\20260821-193623</c>) is the same shape: 36 pickups, press to
/// <c>0f 01 RemovePlayer</c> 0-3 ms, <c>092d</c> answered in the same millisecond. The bot burst
/// on this branch measures our press-to-grant at loopback round-trip, single-digit ms.
/// </para>
///
/// <para>
/// <b>Where the time goes instead: the CLIENT.</b> The 2026-08-22 23:04 recording
/// (<c>session_20260822-230411.mkv</c>, 10 fps) shows the item HIGHLIGHT (the white glow, a
/// render-side raycast) landing on an item immediately, and the pickup itself landing 300-800 ms
/// later with no <c>[F] Take</c> caption ever drawn for most items (shotgun 800 ms, helmet
/// 400 ms, shell boxes 300 / 100 ms), while the one item the client explicitly ASKED the string
/// for (<c>0x…818</c>) was picked up 100 ms after its caption appeared. The interaction side of
/// an entity — the thing that turns a key press into <c>PlayerSelect</c> and draws the caption —
/// is the <c>ClientInteractComponent</c> attached by <c>eb 04</c>, and components are ticked by
/// the NPC entity's per-frame update <c>FUN_140525cd0</c>.
/// </para>
/// <para>
/// <b>That update is THROTTLED for every entity the client has no full data for</b>, and a ground
/// item never gets any. Round 37's door work decompiled the gate
/// (<c>out\wave20260822-r37\doors-report.md</c> §3, read-only Ghidra): before ticking components
/// the update asks vtable <c>+0x6d0</c> = <c>FUN_140502d20</c> whether to skip the frame, and
/// while <c>entity+0x8d4</c> bit <c>0x40</c> ("no full data yet", set by the constructor) is set
/// the entity is updated only once per <c>maxIntervalMs</c> — the filmed door swings put that at
/// ~100 ms. The bit is cleared by exactly four handlers, all of them the full-data packets
/// (<c>0xda</c>/<c>0xdb</c>/<c>0xdc</c> and the PC path). A loot <c>d7</c> carries
/// <c>isLightweight = 1</c> (the reference's byte), which sets bit <c>0x10</c> and stops the
/// client from ever asking <c>0f 45</c> for it; the client's <c>0xe1 RequestObject</c> never
/// names loot either (0 in the 23:04 session, 0 in the morning session, 0 in the reference). So
/// every ground item lives its whole life on the hard throttle: its interact component is
/// polled at ~10 Hz while the glow is drawn every frame, and a press that lands between two
/// polls is a press at nothing. Promoting doors with one <c>0xdb</c> in the spawn burst is what
/// took them from "choppy" to "CONFIRMED PERFECT" (round 37 → 38 click tests); this is the same
/// packet for the same reason, for loot.
/// </para>
///
/// <para>
/// <b>What the switch does.</b> ON: every ground-loot entity's spawn burst — the
/// streamer's (<see cref="ZoneWorldStream"/>), the dropper's and the viewers' copy of a dropped
/// item (<see cref="ZoneLoot.Drop"/>) — puts one <c>0xdb LightweightToFullNpc</c>
/// (<see cref="ZoneFullEntity.FullNpc"/>, 239 B, the identical body <see cref="ZoneRequestObject"/>
/// has answered <c>0xe1</c> with since round 33 and <see cref="ZoneDoors.SmoothDoorTick"/> sends
/// for doors) immediately after the <c>0xd7</c>, then attaches the two loot components. The
/// client's handler (<c>FUN_140409670</c>) finds the entity by transientId,
/// applies an empty attachment set and clears bit <c>0x40</c>; it is idempotent, so a later
/// <c>0xe1</c> answer is a harmless no-op. OFF: the reference burst byte for
/// byte (<c>d7 + eb 04 + eb 04</c>), preserving the ClientNpcComponent's world-item state.
/// </para>
/// <para>
/// <b>ROUND 42 — component-final ordering.</b> Round 40 correctly identified that a promotion
/// sent <i>after</i> <c>ClientNpcComponent</c> can overwrite the component state that native
/// Proximity validation reads. Turning promotion off preserved the state but restored the
/// lightweight entity's roughly 100 ms interaction throttle, and the next click test still sent
/// zero proximity actions. The safe composition is therefore <c>d7 + db + eb04 + eb04</c>: clear
/// the throttle first, then make the loot-specific <c>ClientNpcComponent.isWorldItem</c> write the
/// final state. It keeps both requirements instead of choosing one of them.
/// </para>
/// </summary>
internal static class ZoneSnappyPickup
{
    /// <summary>
    /// <b>OFF-SWITCH — ROUND 42 (default ON).</b> See the class remarks.
    /// </summary>
    // ROUND 42: the promotion now rides BEFORE the components. ClientNpcComponent.isWorldItem is
    // consequently the final write, while 0xdb still removes the ~100 ms lightweight throttle.
    internal static readonly bool SnappyPickup = true;

    /// <summary>How many loot promotions have gone out this run (the streamer's and the drop path's).</summary>
    internal static int Promoted;

    /// <summary>
    /// The promotion that rides immediately after <c>0xd7</c> and BEFORE the two ground-loot
    /// components. Empty for anything that is not loot and when the switch is off.
    /// </summary>
    public static IEnumerable<byte[]> SpawnPromote(WorldEntity entity)
    {
        if (!SnappyPickup || entity.Kind != WorldEntityKind.Loot)
        {
            yield break;
        }

        Promoted++;
        yield return ZoneFullEntity.FullNpc(entity.TransientId, entity.CharacterId);
    }

    /// <summary>Boot line, so a click-test log says which position the switch is in.</summary>
    public static void SelfCheck()
    {
        var probe = new WorldEntity
        {
            CharacterId = 0x2000000000000001UL,
            TransientId = 12_967,
            ModelId = 9,
            Kind = WorldEntityKind.Loot,
            Name = string.Empty,
            X = 0f,
            Y = 0f,
            Z = 0f,
            Rotation = (0f, 0f, 0f, 1f),
            ItemDefinitionId = 1353,
            StackCount = 1,
            RenderDistance = 150f,
        };

        int before = Promoted;
        byte[][] burst = [.. SpawnPromote(probe)];
        Promoted = before;

        Console.WriteLine(
            SnappyPickup
                ? "[LOOT] SnappyPickup ON — every ground-loot spawn burst (streamer + drop) is "
                    + $"d7 + one 0xdb LightweightToFullNpc ({burst[0].Length} B, transientId "
                    + $"{probe.TransientId}): it clears the client's \"no full data yet\" bit "
                    + "(entity+0x8d4 & 0x40) and takes the item OFF the ~100 ms entity-update "
                    + "throttle (FUN_140502d20) that otherwise polls its interact component at "
                    + "~10 Hz for its whole life; the two eb04 components ride AFTER it, so "
                    + "ClientNpcComponent.isWorldItem is the final native state"
                : "[LOOT] SnappyPickup OFF — retail/reference ground-loot burst restored "
                    + "(d7 + eb04 + eb04, no generic 0xdb). ClientNpcComponent.isWorldItem stays "
                    + "intact so the native Proximity MoveItem validator can accept ground drags");
    }
}
