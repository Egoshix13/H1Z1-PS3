using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <c>ProximateItemBase</c> (<c>0xf9</c>) sub 1 — the PROXIMITY panel, the strip of nearby
/// ground items the inventory window draws down its left-hand side.
///
/// <para>
/// <b>This packet moved between protocol versions and the old plan was wrong.</b> On 1080 the
/// list arrived as <c>ClientUpdate.ProximateItems</c> (<c>0x11 0x0031</c>). 1087 REMOVED that
/// sub-opcode, which shifted every ClientUpdate sub above it down by one — so on this client
/// <c>11 31 00</c> decodes as <c>TextAlert</c>. Sending the "obvious" packet would have fired
/// text alerts at the player instead of populating a panel, which is the kind of failure that
/// looks like nothing happening (findings.md:4765, :5033).
/// </para>
/// <para>
/// The relocation is <c>ProximateItemBase 0xf9</c> with a <b>u8</b> sub, and sub 1 is the full
/// list refresh. Its payload is field-for-field the 1080 array.
/// </para>
///
/// <para><b>The wire, byte-walked from the client's own readers</b> — <c>out/proximateitem_sub1.c</c>
/// (<c>FUN_140608b00</c>, which re-reads <c>buf[0]</c> as the base and <c>buf[1]</c> as the sub,
/// so TWO header bytes), <c>out/proximateitem_sub1_listparser.c</c> (<c>FUN_140607bc0</c>) and
/// <c>out/proximateitem_element.c</c> (<c>FUN_140372230</c>):</para>
/// <code>
///   u8   0xf9
///   u8   0x01
///   u32  count
///   per element:
///     u32  itemDefinitionId          ← the list's KEY, read by the list parser itself
///     ...  the standard 62-byte item element   (FUN_140372230, field for field
///          the same reader ItemAdd and the container packets feed)
///     u64  associatedCharacterGuid   ← read by the list parser AFTER the element
/// </code>
/// <para>
/// 74 bytes per element, 6 bytes of frame. The element reader is literally the same function the
/// container list uses, which is why <see cref="ZoneInventory.WriteWorldItemElement"/> is a thin
/// wrapper over the writer that already feeds it rather than a second copy of 62 bytes.
/// </para>
///
/// <para>
/// <b>When it is sent.</b> Two triggers, and the second one is a finding rather than a design
/// choice. (1) The proximity SET changing as the player walks — this file keeps the last set per
/// session and only speaks when it differs, so standing still is silent. (2) The inventory window
/// opening. The 2017 client never sends <c>FirstTimeEvent.NotifySystem</c>, which is the only
/// populate trigger the reference had; it reports the window opening through
/// <c>WallOfData.UIEvent</c> instead (log-proven, HANDOFF round-4 audit fix 5). So the UIEvent
/// handler calls <see cref="OnInventoryOpened"/>.
/// </para>
/// </summary>
internal static class ZoneProximity
{
    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): the proximity list is built and sent. False: this file
    /// is inert and the panel stays empty, which is the pre-round-21 behaviour.
    ///
    /// <para>
    /// Turn it off first if the inventory window starts misbehaving near ground loot: the element
    /// writer is shared with the container packets, so a defect here and a defect there look the
    /// same from the outside.
    /// </para>
    /// </summary>
    internal static readonly bool Enabled = true;

    private const byte ProximateItemBase = 0xf9;

    /// <summary>u8, not u16 — <c>FUN_140608b00</c> re-reads the sub from <c>buf[1]</c> and the
    /// list count starts at <c>buf[2]</c>.</summary>
    private const byte ListSub = 0x01;

    /// <summary>
    /// How near an item has to be to appear in the panel, in world units.
    ///
    /// <para>
    /// <b>2, and it is the reference's own number</b> — <c>proximityItemsDistance</c> in its
    /// <c>config.yaml:5</c>, used by <c>getProximityItems</c> through
    /// <c>isPosInRadiusWithY(2, ..., yDistance 1)</c>. It is deliberately much tighter than this
    /// server's 4-unit interact prompt: the panel is what you can REACH INTO, not what you can
    /// see. If the panel feels like it never populates, this is the number, but changing it is
    /// leaving the reference behind rather than fixing a defect.
    /// </para>
    /// <para>
    /// <b>Round 22 (loot-reachability): this radius is now actually APPLIED.</b> It was not.
    /// <see cref="ZoneWorldObjects.Near"/> takes its radius argument only to pick which grid cells
    /// to walk, and then keeps every entity inside <c>entity.RenderDistance</c> — 150 for loot. So
    /// <c>Near(x, z, 2)</c> returned the loot of a whole 384 x 384 metre block of cells and the
    /// panel listed items a hundred metres away. See <see cref="ProximityWithY"/>.
    /// </para>
    /// </summary>
    private const float ProximityRadius = 2f;

    /// <summary>
    /// <b>ROUND 23 — the reference's interact reach, and it is deliberately 0.2 wider than the
    /// panel's own radius.</b>
    ///
    /// <para>
    /// <c>zonepackethandlers.ts:3696</c>, the ground-item branch of <c>MoveItem</c>:
    /// </para>
    /// <code>
    ///   isPosInRadius(
    ///     server.proximityItemsDistance + 0.2,   // It doesn't always reach otherwise
    ///     client.character.state.position,
    ///     sourceCharacter.state.position)
    /// </code>
    /// <para>
    /// The comment is the reference author's own. A row can be listed in the panel at exactly
    /// 2.000 m and then move fractionally out of reach between the list being built and the click
    /// landing; without the margin that click is refused and the tile flashes red — which is what
    /// the 2026-08-20 21:20 session recorded on the AK-47 tile. Carried by
    /// <see cref="ZoneLoot.PanelReachEnabled"/>.
    /// </para>
    /// </summary>
    public const float PickupReach = ProximityRadius + 0.2f;

    /// <summary>The vertical half-height the reach test allows, matching the panel's own.</summary>
    public const float PickupReachY = ProximityYDistance;

    /// <summary>
    /// <b>ROUND 24 — the ONE reach every pickup path shares.</b> 4 world units: the radius inside
    /// which <c>ZonePacketHandler</c> answers <c>Command.InteractionString</c> and therefore the
    /// radius inside which the client is willing to send <c>Command.InteractRequest</c> at all.
    ///
    /// <para>
    /// It is not a new number — <c>ZonePacketHandler.InteractionDistance</c> has been 4 since the
    /// first entity was spawned and now reads it from here so that there is one definition. What
    /// is new is that <see cref="ZoneLoot.Pickup"/> applies it to the panel and the context menu
    /// too, instead of holding those to <see cref="PickupReach"/> while leaving the interact key
    /// ungated. See <see cref="ZoneLoot.UnifiedPickupReach"/> for the 18:05 log lines that show
    /// the two gates contradicting each other about one item.
    /// </para>
    /// </summary>
    public const float InteractReach = 4f;

    /// <summary>
    /// <b>OFF-SWITCH — the proximity panel lists what is at your FEET.</b> True (default): the
    /// nearby set is <see cref="ZoneWorldObjects.NearWithY"/>, the reference's
    /// <c>isPosInRadiusWithY</c>. False: the round-21
    /// <see cref="ZoneWorldObjects.Near"/> call, restored exactly.
    ///
    /// <para>
    /// <b>Two defects, one line.</b> The 2026-08-20 19:35 click test logged
    /// <c>proximity 32 item(s) within 2m — ProximateItems.List 2374 B</c>, and 23, 25 and 22 in
    /// the same walk. Thirty-two items inside a two-metre circle is not a pile.
    /// </para>
    /// <list type="number">
    /// <item>
    /// <b>The radius was never applied.</b> <see cref="ZoneWorldObjects.Near"/> uses its
    /// <c>maximumRadius</c> argument ONLY to choose grid cells (128 units each) and then tests
    /// <c>distanceSquared &lt;= entity.RenderDistance * entity.RenderDistance</c> — the ENTITY's
    /// own 150-unit render distance, not the caller's radius. Asking for 2 metres returned
    /// everything the streaming radius covers inside a 3 x 3 block of cells. That is the whole of
    /// the 22-32. It is invisible at every other call site, because every other caller passes a
    /// radius of 150 or 180 anyway and gets what it asked for by accident.
    /// </item>
    /// <item>
    /// <b>The reference's test is 3-D here, and only here.</b>
    /// <c>getProximityItems</c> (<c>zoneserver.ts:1749-1757</c>) uses
    /// <c>isPosInRadiusWithY(this.proximityItemsDistance, ..., yDistance)</c> with
    /// <c>yDistance = 1</c>, widened to 1.8 when the player stands below the item
    /// (<c>client.character.state.position[1] &lt; object.state.position[1] - 0.5</c>). Without
    /// the Y half, a two-storey building's upper floor is "within 2 m" of its lower one. Streaming
    /// stays XZ-only — see the note on <see cref="ZoneWorldObjects.Near"/> for why that is right
    /// for streaming and wrong here.
    /// </item>
    /// </list>
    /// <para>
    /// <see cref="ZoneWorldObjects.NearWithY"/> (shipped by r22-loot-system, used by nobody until
    /// now) fixes both: it tests against the radius it is given AND against the Y tolerance, with
    /// the 1.8 widening done internally.
    /// </para>
    /// </summary>
    internal static readonly bool ProximityWithY = true;

    /// <summary>
    /// The reference's <c>yDistance</c> for the proximity query: <b>1</b> metre, widened to 1.8 by
    /// <see cref="ZoneWorldObjects.NearWithY"/> when the player is standing under the item
    /// (<c>zoneserver.ts:1749-1757</c>). Roughly "the floor I am on".
    /// </summary>
    private const float ProximityYDistance = 1f;

    /// <summary>
    /// Recomputes the nearby set and returns the packet if it changed. Called off the position
    /// update, which is this server's only clock.
    /// </summary>
    public static List<byte[]> OnPositionUpdate(ZoneSession session)
    {
        if (!Enabled || !session.WorldReleased || !session.HasPlayerPosition)
        {
            return [];
        }

        // ROUND 27 — the [F] caption, pushed before the first press. A different set with a
        // different radius from the panel's, so it runs BEFORE the "panel unchanged" gate below:
        // the panel is what you can reach INTO (2 m), the prompt is what you can USE (4.5 m), and
        // a player walking up to a door changes the second long before the first.
        // See ZoneInteraction.PromptSweep for why the reference does not do this and why we do.
        List<byte[]> prompts = ZoneInteraction.PromptSweep(session);

        List<WorldEntity> near = Nearby(session);

        // Only speak when the set actually differs. A player standing on a pile of loot generates
        // a position update every 30 ms and rebuilding a 74-byte-per-item list at that rate — for
        // a panel whose contents have not moved — is exactly the kind of send this server budgets
        // against everywhere else.
        if (!Changed(session, near))
        {
            return prompts;
        }

        session.ProximateItems.Clear();
        foreach (WorldEntity entity in near)
        {
            session.ProximateItems.Add(entity.CharacterId);
        }

        byte[] packet = List(session, near);

        Console.WriteLine(
            $"[LOOT] {session.Remote}    proximity {near.Count} item(s) within {ProximityRadius:0}m "
                + $"— ProximateItems.List {packet.Length} B");

        prompts.Add(packet);
        return prompts;
    }

    /// <summary>
    /// The inventory window opened. Sends the list unconditionally — the window has just been
    /// built and has nothing in its panel, so "unchanged since last time" is not a reason to stay
    /// quiet here.
    /// </summary>
    public static List<byte[]> OnInventoryOpened(ZoneSession session)
    {
        if (!Enabled)
        {
            return [];
        }

        List<WorldEntity> near = Nearby(session);

        session.ProximateItems.Clear();
        foreach (WorldEntity entity in near)
        {
            session.ProximateItems.Add(entity.CharacterId);
        }

        byte[] packet = List(session, near);

        Console.WriteLine(
            $"[LOOT] {session.Remote}    InventoryWindow/open — proximity {near.Count} item(s), "
                + $"ProximateItems.List {packet.Length} B");

        return [packet];
    }

    /// <summary>
    /// Forces the next position update to re-send the list. Used after a pickup or a drop, where
    /// the set has provably changed but the player has not moved.
    /// </summary>
    public static void Invalidate(ZoneSession session) => session.ProximateItems.Add(0);

    /// <summary>
    /// Unclaimed ground loot inside <see cref="ProximityRadius"/> that this client has actually
    /// been sent.
    ///
    /// <para>
    /// The "has been sent" test is not decoration. The panel's entries are clickable and a click
    /// names the entity guid back to us; offering a guid the client has never been told about
    /// produces a click the client cannot resolve and a pickup that silently does nothing.
    /// </para>
    /// </summary>
    private static List<WorldEntity> Nearby(ZoneSession session)
    {
        var near = new List<WorldEntity>();

        if (!ZoneWorldObjects.Populated)
        {
            return near;
        }

        // The reference's proximity test is isPosInRadiusWithY, NOT the XZ streaming test:
        // getProximityItems (zoneserver.ts:1749) passes yDistance 1, widened to 1.8 when the
        // player stands below the item. Near() additionally never applied the 2-metre radius at
        // all — it keeps everything inside the entity's own 150-unit RenderDistance. Both are
        // why the 2026-08-20 click logged 32 items "within 2m". See ProximityWithY.
        foreach (WorldEntity entity in ProximityWithY
            ? ZoneWorldObjects.NearWithY(
                session.PlayerX, session.PlayerY, session.PlayerZ,
                ProximityRadius, ProximityYDistance)
            : ZoneWorldObjects.Near(session.PlayerX, session.PlayerZ, ProximityRadius))
        {
            if (entity.Kind != WorldEntityKind.Loot
                || entity.Claimed
                || !session.SpawnedEntities.Contains(entity.CharacterId))
            {
                continue;
            }

            near.Add(entity);

            if (near.Count >= MaximumEntries)
            {
                break;
            }
        }

        return near;
    }

    /// <summary>
    /// A cap on the list, because a KOTK loot room can hold dozens of items inside six metres and
    /// the panel only draws a handful. 32 × 74 bytes + 6 = 2,374 bytes, comfortably inside one
    /// reliable fragment run.
    /// </summary>
    private const int MaximumEntries = 32;

    private static bool Changed(ZoneSession session, List<WorldEntity> near)
    {
        if (session.ProximateItems.Count != near.Count)
        {
            return true;
        }

        foreach (WorldEntity entity in near)
        {
            if (!session.ProximateItems.Contains(entity.CharacterId))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Builds <c>ProximateItems.List</c> for an explicit set of world items.</summary>
    public static byte[] List(ZoneSession session, IReadOnlyList<WorldEntity> items)
    {
        var w = new PacketWriter(FrameBytes + (items.Count * ElementBytes) + 16);

        w.WriteUInt8(ProximateItemBase);
        w.WriteUInt8(ListSub);
        w.WriteUInt32((uint)items.Count);

        foreach (WorldEntity entity in items)
        {
            // The list's own key, read by FUN_140607bc0 BEFORE it hands the cursor to the element
            // reader. The reference writes the item definition id here and so does the container
            // list, which keys its dictionary the same way.
            w.WriteUInt32(entity.ItemDefinitionId);

            ZoneInventory.WriteWorldItemElement(w, entity);

            // associatedCharacterGuid — read by the LIST parser after the element (puVar6[0xb]).
            // For ground loot the reference names the ItemObject's own character guid, which is
            // the guid a click on this row will send back to us in RequestUseItem.
            w.WriteUInt64(entity.CharacterId);
        }

        byte[] packet = w.ToArray();
        int expected = FrameBytes + (items.Count * ElementBytes);

        if (packet.Length != expected)
        {
            Console.WriteLine(
                $"[LOOT] ⚠️ ProximateItems.List is {packet.Length} bytes, expected {expected} for "
                    + $"{items.Count} item(s) — the client's list parser clamps on a short read "
                    + "and drops the rest of the list WITHOUT a word");
        }

        return packet;
    }

    /// <summary>2 header + 4 count.</summary>
    private const int FrameBytes = 6;

    /// <summary>4 key + 62 item element + 8 associatedCharacterGuid.</summary>
    private const int ElementBytes = 74;

    /// <summary>
    /// Boot check. Builds a one-item list from a synthetic entity and asserts the byte count —
    /// the only oracle available offline, and the failure mode this guards against (an element one
    /// field short) is silent on the wire.
    /// </summary>
    public static void SelfCheck()
    {
        // Reference session 20260821-193623, packet line 2971. The ItemObject character guid
        // (0x0876...) appears as owner + associated character, while the item element carries
        // the independent positive 0x3000... item guid. That distinction is load-bearing:
        // FUN_1405bc160 returns ErrorBadItem (2) before sending RequestUseItem when itemGuid <= 0.
        const ulong ReferenceCharacterId = 0x0876430112ef97cfUL;
        const ulong ReferenceItemGuid = 0x30000000002850d8UL;
        const string ReferenceOneItem =
            "f90101000000df080000df08000000000000d85028000000003001000000000000000000000000000000000000000000000000000000000000000001cf97ef120143760800000000cf97ef1201437608";

        var probe = new WorldEntity
        {
            CharacterId = ReferenceCharacterId,
            ItemGuid = ReferenceItemGuid,
            TransientId = 1,
            ModelId = 9,
            Kind = WorldEntityKind.Loot,
            Name = string.Empty,
            X = 0f,
            Y = 0f,
            Z = 0f,
            Rotation = (0f, 0f, 0f, 1f),
            ItemDefinitionId = 2271,
            StackCount = 1,
            RenderDistance = 150f,
        };

        byte[] one = List(null!, [probe]);

        bool bytesOk = Convert.ToHexString(one).Equals(
            ReferenceOneItem, StringComparison.OrdinalIgnoreCase);
        bool identityOk = probe.ItemGuid != probe.CharacterId && (long)probe.ItemGuid > 0;
        List<WorldEntity> world = ZoneWorldObjects.LootSnapshot();
        int invalidWorldGuids = world.Count(
            entity => (long)entity.ItemGuid <= 0 || entity.ItemGuid == entity.CharacterId);
        int distinctWorldGuids = world.Select(entity => entity.ItemGuid).Distinct().Count();
        bool worldIdentityOk = invalidWorldGuids == 0 && distinctWorldGuids == world.Count;
        string verdict = one.Length == FrameBytes + ElementBytes
            && bytesOk
            && identityOk
            && worldIdentityOk
            ? "OK"
            : "MISMATCH";

        Console.WriteLine(
            $"[LOOT] proximity self-check {verdict} — ProximateItems.List with 1 item is "
                + $"{one.Length} B (expected {FrameBytes + ElementBytes}); opcode "
                + $"{one[0]:x2} {one[1]:x2}, captured row "
                + $"{(bytesOk ? "byte-identical" : "DIFFERS")}; item guid "
                + $"0x{probe.ItemGuid:x16} is positive and distinct from ItemObject "
                + $"0x{probe.CharacterId:x16}={identityOk}; world rows {world.Count}, positive + "
                + $"distinct={worldIdentityOk} ({invalidWorldGuids} invalid, "
                + $"{distinctWorldGuids} unique); Enabled={Enabled}, radius "
                + $"{ProximityRadius:0}m"
                + (ProximityWithY
                    ? $", Y-aware +/-{ProximityYDistance:0}m (NearWithY — the radius is now "
                        + "actually applied; round 21 returned everything inside the entity's "
                        + "own 150 m render distance)"
                    : " — ⚠ ProximityWithY=false: XZ-only AND the 2 m radius is NOT applied, so "
                        + "the panel lists the whole 150 m stream"));

        if (!bytesOk)
        {
            Console.WriteLine($"[LOOT]   ref : {ReferenceOneItem}");
            Console.WriteLine($"[LOOT]   ours: {Convert.ToHexString(one).ToLowerInvariant()}");
        }
    }
}
