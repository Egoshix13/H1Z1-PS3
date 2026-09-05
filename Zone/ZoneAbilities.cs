using System.Net;
using System.Runtime.CompilerServices;
using LoginServer.Data;
using LoginServer.Soe;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 25 (combat-oracle) — the ability manager, and why the trigger never armed.</b>
///
/// <para>
/// On 2026-08-21 the user played the click-proven TS-1087 reference for eight minutes and shot,
/// reloaded and switched weapons perfectly. On OUR server, the same evening, with the same client,
/// he could do none of it. The two sessions side by side say why in one line: the reference sent
/// <b>71</b> <c>Abilities.SetActivatableAbilityManager</c> and <b>70</b>
/// <c>Abilities.UninitAbility</c> packets; this server has never sent a single one of either.
/// </para>
///
/// <para>
/// <c>Abilities.SetActivatableAbilityManager</c> (<c>0xa1 0x05</c>) is the client's whole
/// per-loadout-slot table of "what can this slot DO". It is not decoration: with the manager
/// empty, no loadout slot is activatable, so the client refuses to arm the item in the hand and
/// never emits a <c>Weapon.Weapon</c> at all — which is exactly what our 19:24 session shows
/// (ONE <c>0x83</c> in nine minutes, and that one thrown with a grenade in hand; zero reload
/// packets; nothing for this server to reject). The failure had no error because there was no
/// request.
/// </para>
///
/// <para>
/// <b>THE REFERENCE'S OWN SHAPE</b>, from its <c>updateLoadout</c> (character.ts:1113) and
/// <c>pGetActivatableAbilities</c> / <c>pGetActivatableAbility</c> (character.ts:1453-1514), and
/// confirmed field-by-field by parsing its session's 315-byte packet under its OWN schema:
/// </para>
/// <code>
///   a1 05 | u32 count
///     per ability:  u32 loadoutSlotId | u32 abilityLineId
///                   u32 n | n x { u32 abilityId, u32 abilityId, u32 0 }
///                   u32 2 | u32 itemDefinitionId | u8 0x40
/// </code>
/// <para>
/// The list is: ONE hardcoded head entry (loadout slot 1, item 83, ability 1111164 — the
/// reference's own comment says it is "hardcoded one weapon ability to fix fists after
/// respawning"), then one entry per occupied loadout slot in ascending slot order. The ability id
/// is the item's <c>ACTIVATABLE_ABILITY_ID</c> from the <b>2016</b> <c>ServerItemDefinitions.json</c>
/// — which for a GUN is 0 and for the FISTS (item 85) is 1111157. The fists entry alone carries
/// TWO array elements: <c>1111278</c> first, then the fists ability. Every entry ends
/// <c>02 00 00 00 | itemDefinitionId | 0x40</c>.
/// </para>
///
/// <para>
/// <b>WHY THE 2016 SHEET AND NOT THE 2017 ONE.</b> The 2017 cut says item 85 has
/// <c>ACTIVATABLE_ABILITY_ID</c> 0; the reference's packet plainly carries 1111157 for it. The
/// reference loads <c>2016/dataSources/ServerItemDefinitions.json</c> (zoneserver.ts:419, with a
/// 2026-08-13 comment explaining the revert from the 2017 union), so that is the sheet this
/// packet must be built from — <see cref="GameData.ItemColumn"/>, not
/// <see cref="GameData.Item2017Column"/>. Reading the wrong sheet here costs the fists their
/// ability and nothing else visibly changes, which is the worst kind of wrong.
/// </para>
///
/// <para>
/// <b>Abilities.UninitAbility</b> (<c>0xa1 0x03</c>) is 12 payload bytes,
/// <c>u32 4 | u32 abilityId | u32 3</c>, and the reference sends it on every draw and holster
/// (<c>abilitiesmanager.deactivateAbility</c>, :487) — twice per hotbar press, once for the
/// weapon being put away and once for the one being drawn.
/// </para>
///
/// <para>
/// <b>HOW THIS IS WIRED IN, and why it is not a dozen edits to other agents' files.</b> The
/// reference's invariant is simply that <c>updateLoadout</c> sends
/// <c>Loadout.SetLoadoutSlots</c> and <c>Abilities.SetActivatableAbilityManager</c> TOGETHER, to
/// the owning client, every single time. There are thirteen places in this server that send an
/// <c>87 04</c> and eleven of them belong to other agents this round, so instead of thirteen
/// edits <see cref="FollowLoadout"/> enforces the invariant at the two chokepoints every outbound
/// burst passes through (<c>ZonePacketHandler.Handle</c> and <c>ZonePacketHandler.PushTo</c>): an
/// <c>87 04</c> addressed to this session's OWN character is followed by the manager, exactly as
/// <c>updateLoadout</c> does. The packet carries no character id of its own, so it must only ever
/// be appended for the owner — which is what the character-id test in the loop is for.
/// </para>
///
/// <para>
/// <b>Inbound.</b> <c>Abilities.InitAbility</c> / <c>UpdateAbility</c> are what the client sends
/// when a MELEE swing starts and lands (the reference's own comment: "AbilityUpdate is sent twice
/// for each melee hit, once as soon as you click, and a second time on the actual hit"). The
/// reference session has 2 and 7 of them, all carrying ability 1111157 — the fists. They used to
/// fall into <see cref="ZoneMount.OnAbilities"/>, which is only interested in the vehicle turbo
/// and dropped them with a log line. Vehicle ability ids still go there; everything else now
/// resolves a melee hit here.
/// </para>
/// </summary>
internal static class ZoneAbilities
{
    // =============================================================================================
    //
    //  OFF-SWITCHES. `static readonly`, not `const`, so the other arm of each guard stays
    //  reachable and the repo keeps building at zero warnings.
    //
    // =============================================================================================

    /// <summary><b>OFF-SWITCH 1 — the whole file.</b> False is byte-for-byte the pre-round-25
    /// server: no manager, no uninit, and inbound <c>0xa1</c> goes straight back to
    /// <see cref="ZoneMount.OnAbilities"/>.</summary>
    internal static readonly bool Enabled = true;

    /// <summary><b>OFF-SWITCH 2 — the outbound manager only.</b> False stops
    /// <see cref="FollowLoadout"/> adding anything, which restores the exact outbound burst of
    /// round 24 while leaving the inbound melee path in place.</summary>
    internal static readonly bool SendManager = true;

    /// <summary><b>OFF-SWITCH 3 — melee damage.</b> False parses and logs the swing and hurts
    /// nobody.</summary>
    internal static readonly bool MeleeDamage = true;

    // =============================================================================================
    //
    //  WIRE CONSTANTS
    //
    // =============================================================================================

    internal const byte AbilitiesBase = 0xa1;

    internal const byte SubInitAbility = 0x01;
    internal const byte SubUpdateAbility = 0x02;
    internal const byte SubUninitAbility = 0x03;
    internal const byte SubSetActivatableAbilityManager = 0x05;

    /// <summary>The reference's hardcoded head entry: loadout slot 1, item 83, ability 1111164.
    /// Its own comment — "hardcoded one weapon ability to fix fists after respawning".</summary>
    internal const uint HeadEntryItemDefinitionId = 83;

    internal const uint HeadEntryAbilityId = 1_111_164;

    /// <summary>The extra element the FISTS entry carries in front of its own ability id
    /// (character.ts:1469). Not a typo for the fists ability (1111157) — both are present.</summary>
    internal const uint FistsExtraAbilityId = 1_111_278;

    /// <summary><c>unknownDword3</c>, always 2 in every entry of every captured packet.</summary>
    private const uint EntryTrailerDword = 2;

    /// <summary><c>unknownByte</c>, always 0x40.</summary>
    private const byte EntryTrailerByte = 0x40;

    /// <summary><c>abilityLineId</c>. The reference passes 1 for every entry — it initialises
    /// <c>abilityLineId = 1</c> and never increments it (character.ts:1506).</summary>
    private const uint AbilityLineId = 1;

    /// <summary><c>deactivateAbility</c>'s two fixed dwords (abilitiesmanager.ts:487-499).</summary>
    private const uint UninitDword1 = 4;

    private const uint UninitDword2 = 3;

    private const byte LoadoutBase = 0x87;

    private const byte SetLoadoutSlotsSub = 0x04;

    // =============================================================================================
    //
    //  PER-SESSION STATE. A weak table rather than a field on ZoneSession: ZoneSession is a shared
    //  file this round and this is one agent's bookkeeping, not session identity.
    //
    // =============================================================================================

    private sealed class AbilityState
    {
        /// <summary>The <c>currentSlotId</c> of the last <c>87 04</c> we followed, so a hotbar
        /// press can be told from a plain loadout re-send.</summary>
        public uint LastCurrentSlot;

        public bool Seen;

        /// <summary>Set by <c>InitAbility</c>, cleared by the <c>UpdateAbility</c> that lands.
        /// The reference calls this <c>abilityInitTime</c> (character.ts).</summary>
        public long MeleeInitMs;

        public string MeleeHitLocation = string.Empty;

        public int ManagersSent;

        public int MeleeSwings;

        /// <summary>ROUND 26. Set the moment the client sends its first
        /// <c>Character.WeaponStance</c>. Until it does, this server keeps re-asserting the
        /// initial stance on every draw — see <see cref="FullCharacterWeaponInit"/>.</summary>
        public bool ClientToldUsStance;

        public int StancesSent;
    }

    private static readonly ConditionalWeakTable<ZoneSession, AbilityState> States = [];

    private static AbilityState StateOf(ZoneSession session) =>
        States.GetValue(session, static _ => new AbilityState());

    // =============================================================================================
    //
    //  THE TABLE
    //
    // =============================================================================================

    /// <summary>
    /// An item's <c>ACTIVATABLE_ABILITY_ID</c>, from the <b>2016</b> item sheet — the sheet the
    /// reference itself reads (see this class's remarks for why the 2017 cut is the wrong one
    /// here). 0 for anything with no ability, which is most items including every gun.
    /// </summary>
    public static uint AbilityIdOf(uint itemDefinitionId) =>
        GameData.ItemColumn(itemDefinitionId, "ACTIVATABLE_ABILITY_ID");

    /// <summary>Does the 2016 sheet have a row for this id at all? The reference skips a loadout
    /// slot whose item definition it cannot find (<c>if (!itemDefinition) return;</c>), so this
    /// server must skip the same ones or the two packets differ in length.</summary>
    private static bool Has2016Row(uint itemDefinitionId) =>
        GameData.ItemColumn(itemDefinitionId, "ID") == itemDefinitionId;

    /// <summary>
    /// <c>Abilities.UninitAbility</c> (<c>a1 03</c>), 14 bytes on the wire.
    /// <c>abilitiesmanager.deactivateAbility</c>, :487. The reference's own bytes for the fists,
    /// from its session: <c>a1 03 04000000 75f41000 03000000</c>.
    /// </summary>
    public static byte[] UninitAbility(uint abilityId)
    {
        var w = new PacketWriter(16);
        w.WriteUInt8(AbilitiesBase);
        w.WriteUInt8(SubUninitAbility);
        w.WriteUInt32(UninitDword1);
        w.WriteUInt32(abilityId);
        w.WriteUInt32(UninitDword2);
        return w.ToArray();
    }

    /// <summary><c>Abilities.SetActivatableAbilityManager</c> for a session's loadout.</summary>
    public static byte[] SetActivatableAbilityManager(ZoneSession session) =>
        SetActivatableAbilityManager(session.Loadout);

    /// <summary>
    /// The writer proper, with no session — so the self-check can feed it the reference session's
    /// own loadout occupants and demand the reference session's own 315 bytes back.
    ///
    /// <para>
    /// <c>pGetActivatableAbilities</c> (character.ts:1486): the hardcoded head entry, then one
    /// entry per loadout occupant whose item definition resolves, in ascending slot order (the
    /// reference iterates <c>Object.values(this._loadout)</c>, whose integer-like keys enumerate
    /// ascending).
    /// </para>
    /// </summary>
    public static byte[] SetActivatableAbilityManager(
        IReadOnlyDictionary<uint, InventoryItem> loadout)
    {
        var entries = new List<(uint Slot, uint ItemDefinitionId)>(loadout.Count + 1)
        {
            // The reference's hardcoded head entry, verbatim. It is NOT derived from the loadout
            // and it is present even when slot 1 is empty.
            (1, HeadEntryItemDefinitionId),
        };

        foreach (KeyValuePair<uint, InventoryItem> occupant in loadout.OrderBy(e => e.Key))
        {
            if (occupant.Value.ItemDefinitionId == 0
                || !Has2016Row(occupant.Value.ItemDefinitionId))
            {
                continue;
            }

            entries.Add((occupant.Key, occupant.Value.ItemDefinitionId));
        }

        var w = new PacketWriter(32 + (entries.Count * 40));
        w.WriteUInt8(AbilitiesBase);
        w.WriteUInt8(SubSetActivatableAbilityManager);
        w.WriteUInt32((uint)entries.Count);

        foreach ((uint slot, uint itemDefinitionId) in entries)
        {
            uint abilityId = AbilityIdOf(itemDefinitionId);
            bool fists = itemDefinitionId == ZoneLoadout.FistsItemDefinitionId;

            w.WriteUInt32(slot);                 // loadoutSlotId
            w.WriteUInt32(AbilityLineId);        // abilityLineId

            w.WriteUInt32(fists ? 2u : 1u);      // unknownArray1 count

            if (fists)
            {
                // The fists carry an extra element IN FRONT of their own ability, and only the
                // fists do (character.ts:1467-1477).
                w.WriteUInt32(FistsExtraAbilityId);
                w.WriteUInt32(FistsExtraAbilityId);
                w.WriteUInt32(0);
            }

            w.WriteUInt32(abilityId);            // unknownDword1 == abilityId
            w.WriteUInt32(abilityId);            // unknownDword2 == abilityId, again
            w.WriteUInt32(0);                    // unknownDword3

            w.WriteUInt32(EntryTrailerDword);    // unknownDword3 (outer), always 2
            w.WriteUInt32(itemDefinitionId);     // itemDefinitionId
            w.WriteUInt8(EntryTrailerByte);      // unknownByte, always 0x40
        }

        return w.ToArray();
    }

    // =============================================================================================
    //
    //  THE INVARIANT: SetLoadoutSlots and the manager travel together.
    //
    // =============================================================================================

    /// <summary>
    /// <c>updateLoadout</c>'s pairing, enforced at the outbound chokepoints.
    ///
    /// <para>
    /// For every <c>Loadout.SetLoadoutSlots</c> in <paramref name="packets"/> that is addressed to
    /// <paramref name="target"/>'s OWN character, append
    /// <c>Abilities.SetActivatableAbilityManager</c> immediately after it — the reference sends
    /// the two together, always, and never sends the manager for anybody else's loadout (the
    /// packet has no character id, so it can only ever mean "mine").
    /// </para>
    /// <para>
    /// When the <c>currentSlotId</c> in that packet has CHANGED — a hotbar press, a draw, a
    /// holster — the reference's <c>switchLoadoutSlot</c> (zoneserver.ts:9020) also brackets the
    /// burst with <c>UninitAbility</c> for the weapon leaving the hand and for the one entering
    /// it, and sends the drawn weapon's <c>RemoteWeapon.Update / Update.SwitchFireMode</c> to the
    /// owner (basefullcharacter.ts:423 — the packet its own comment says is "needed so all weapons
    /// replicate reload and projectile impact"). All three are added here.
    /// </para>
    /// <para>
    /// Returns <paramref name="packets"/> itself when nothing was added, so the common path
    /// allocates nothing.
    /// </para>
    /// </summary>
    public static List<byte[]> FollowLoadout(ZoneSession target, List<byte[]> packets)
        => FollowLoadout(target, packets, RemoteResetToObserversOnly, DeduplicateIdenticalLoadoutOnDraw);

    internal static List<byte[]> FollowLoadout(
        ZoneSession target, List<byte[]> packets, bool remoteResetToObserversOnly,
        bool deduplicateIdenticalLoadoutOnDraw = false)
    {
        if (!Enabled || !SendManager || packets.Count == 0)
        {
            return packets;
        }

        ulong characterId;

        try
        {
            characterId = target.Character.CharacterId;
        }
        catch (Exception)
        {
            // A session with no character yet cannot own a loadout packet.
            return packets;
        }

        // Cheap pre-scan: the overwhelming majority of bursts carry no 87 04 at all.
        bool any = false;

        foreach (byte[] packet in packets)
        {
            if (IsOwnLoadoutSlots(packet, characterId))
            {
                any = true;
                break;
            }
        }

        AbilityState state = StateOf(target);

        // THE FIRST ONE, and why it cannot wait for an 87 04.
        //
        // The reference sends the pair at ClientIsReady, before the player can do anything. This
        // server's first Loadout.SetLoadoutSlots does not go out until the inventory window is
        // opened or something is picked up — so a player who spawns, draws the gun that is already
        // in their loadout and pulls the trigger would have an EMPTY ability manager and no way to
        // fire until they had opened their inventory once. The manager therefore rides out on the
        // first burst after the starter loadout exists, whatever that burst is.
        //
        // PREPENDED, not appended: law 3 says the equipment writer goes last in a burst, and the
        // ability manager is state, not a visual writer. Putting it first cannot disturb that
        // ordering; putting it last could.
        //
        // Gated on ClientIsReady, which is exactly where the reference sends its first one
        // (zonepackethandlers.ts:320-332 is inside the ClientIsReady handler) — and it keeps the
        // packet out of the MENU stage, where nothing is meant to be armable.
        bool needFirst = state.ManagersSent == 0
            && target.ClientIsReadyCount > 0
            && target.Loadout.Count > 0;

        if (!any && !needFirst)
        {
            return packets;
        }

        var expanded = new List<byte[]>(packets.Count + 5);

        if (needFirst && !any)
        {
            expanded.AddRange(FullCharacterWeaponInit(target, state));
        }

        // A SWITCH burst carries MORE THAN ONE 87 04 — the reference sends one per `equipItem`
        // call (the item entering the hand, then the one going back to its passive slot), and
        // since round 25 so does this server's SelectSlot handler. The reference's bracket wraps
        // the WHOLE burst, not each half: UninitAbility(old) goes in front of the first, and
        // UninitAbility(new) behind the last (zoneserver.ts:9026 and :9057). The manager follows
        // EVERY 87 04, because each one is a separate `updateLoadout`.
        int firstLoadoutAt = -1;
        int lastLoadoutAt = -1;

        for (int i = 0; i < packets.Count; i++)
        {
            if (!IsOwnLoadoutSlots(packets[i], characterId))
            {
                continue;
            }

            if (firstLoadoutAt < 0)
            {
                firstLoadoutAt = i;
            }

            lastLoadoutAt = i;
        }

        uint burstSlot = firstLoadoutAt >= 0
            ? BitConverter.ToUInt32(packets[firstLoadoutAt], packets[firstLoadoutAt].Length - 4)
            : state.LastCurrentSlot;

        bool switched = firstLoadoutAt >= 0 && state.Seen && burstSlot != state.LastCurrentSlot;
        uint leavingItem = ItemInSlot(target, state.LastCurrentSlot);
        uint enteringItem = ItemInSlot(target, burstSlot);

        for (int i = 0; i < packets.Count; i++)
        {
            byte[] packet = packets[i];

            if (!IsOwnLoadoutSlots(packet, characterId))
            {
                expanded.Add(packet);
                continue;
            }

            if (i == firstLoadoutAt && switched)
            {
                // switchLoadoutSlot's first act: deactivate the ability of the weapon being put
                // away (zoneserver.ts:9026-9035).
                expanded.Add(UninitAbility(AbilityIdOf(leavingItem)));

                // ================================================================================
                //
                //  ROUND 27 — THE PAIR.
                //
                //  switchLoadoutSlot calls equipItem TWICE: once for the item entering the hand
                //  and once for the one going back to its slung slot, and EACH of those sends its
                //  own Update.SwitchFireMode to the OWNER (basefullcharacter.ts:423-435, whose
                //  comment is "needed so all weapons replicate reload and projectile impact").
                //
                //  The reference session proves the pair on the wire: 67 s2c sub-0x15 packets in
                //  PAIRS one millisecond apart, each pair carrying two DIFFERENT weapon guids —
                //  19:37:15.095/.096 carry 0x300000000023f85f (the AK entering the hand) and
                //  0x300000000024393b (the fists leaving it). Round 25 sent only the first of each
                //  pair, which is why the 21:21 session counted four s2c weapon packets against
                //  the reference's 75.
                //
                // ================================================================================
                // ROUND 33 — RemoteWeapon.Reset FIRST, and the order is the point.
                //
                // the reference implementation's sends a 164-byte Weapon.Weapon{RemoteWeapon.Reset} every time a
                // weapon enters a hand (19 of them in the reference's 50-second match session), listing ALL
                // of that character's weapons with equipmentSlotId 7 on the drawn one and 0 on
                // the stowed ones. This server defined ZoneCombatWire.RemoteReset in round 20 and
                // never wrote it, so a viewer had no weapon object registered for the gun that
                // was being drawn and the Update.FireState / Update.Chamber packets that follow
                // landed on nothing. Reset before the pair; see ZoneCombatWire.RemoteWeaponReset.
                if (RemoteWeaponReset && RemoteWeaponsOf(target, burstSlot) is { Count: > 0 } arsenal)
                {
                    byte[] resetPacket = ZoneCombatWire.RemoteWeaponReset(
                        unchecked((uint)ZoneHeartbeat.ServerClockMs),
                        target.TransientId,
                        arsenal);
                    if (remoteResetToObserversOnly)
                    {
                        ZoneCombat.SendRemoteResetToObservers(target, resetPacket);
                    }
                    else
                    {
                        expanded.Add(resetPacket);
                    }
                }

                foreach (ulong weaponGuid in DrawPairGuids(target, burstSlot, state.LastCurrentSlot))
                {
                    expanded.Add(ZoneCombatWire.RemoteWeaponUpdate(
                        unchecked((uint)ZoneHeartbeat.ServerClockMs),
                        target.TransientId,
                        ZoneCombatWire.UpdateSwitchFireMode,
                        weaponGuid,
                        [0x00, 0x00]));
                }
            }

            expanded.Add(packet);
            expanded.Add(SetActivatableAbilityManager(target));
            state.ManagersSent++;

            if (i == lastLoadoutAt && switched)
            {
                // ...and switchLoadoutSlot's last act: deactivate the NEWLY drawn weapon's ability
                // too (zoneserver.ts:9057-9068). Not a typo in the reference — it deactivates both.
                expanded.Add(UninitAbility(AbilityIdOf(enteringItem)));

                // ROUND 26: re-assert the stance until the client answers with one of its own.
                // The reference only sends this on a full-character-data request, which a local
                // client never makes of itself — so a stance that never arrives never starts, and
                // a weapon in stance 0 never enters a fire state. Self-limiting: NoteClientStance
                // switches it off the moment the client speaks.
                if (!state.ClientToldUsStance)
                {
                    expanded.Add(ZoneFullEntity.WeaponStance(
                        target.Character.CharacterId, InitialWeaponStance));
                    state.StancesSent++;
                }

                Console.WriteLine(
                    $"[ABILITY] {target.Remote} loadout slot {state.LastCurrentSlot} -> "
                        + $"{burstSlot}: UninitAbility({AbilityIdOf(leavingItem)}) + "
                        + $"SetActivatableAbilityManager + UninitAbility({AbilityIdOf(enteringItem)})"
                        + " — switchLoadoutSlot's bracket");
            }
        }

        if (firstLoadoutAt >= 0)
        {
            state.LastCurrentSlot = burstSlot;
            state.Seen = true;
        }

        // Do this AFTER constructing the ability bracket: removing the raw second loadout
        // would move UninitAbility(new) ahead of RHAND. This experiment removes only the
        // repeated loadout packet, preserving both managers and every other packet's order.
        if (switched && deduplicateIdenticalLoadoutOnDraw)
        {
            byte[]? previousLoadout = null;
            for (int i = 0; i < expanded.Count; i++)
            {
                byte[] current = expanded[i];
                if (!IsOwnLoadoutSlots(current, characterId)) continue;
                if (previousLoadout is not null && current.AsSpan().SequenceEqual(previousLoadout))
                {
                    expanded.RemoveAt(i--);
                    continue;
                }
                previousLoadout = current;
            }
        }

        return expanded;
    }

    /// <summary>
    /// The guids <c>switchLoadoutSlot</c>'s two <c>equipItem</c> calls announce, in its order: the
    /// weapon ENTERING the hand first, then the one LEAVING it. A slot holding no weapon
    /// contributes nothing, so drawing a gun from empty hands sends one and swapping two guns
    /// sends two — which is exactly what the reference session's pairs show.
    /// </summary>
    /// <summary>
    /// <b>OFF-SWITCH (default ON = the reference implementation's behaviour).</b> True: a weapon entering a hand is
    /// preceded by <c>RemoteWeapon.Reset</c> (<c>0x15 / 0x01</c>) listing every weapon the
    /// character owns. False: only the <c>Update.SwitchFireMode</c> pair goes out, i.e. rounds
    /// 27-32 exactly.
    /// </summary>
    internal const bool RemoteWeaponReset = true;

    /// <summary>
    /// Recipient correction, validated in the 2026-09-05/06 click tests. In the local h1emu
    /// basefullcharacter.ts equipItem uses sendRemoteWeaponDataToAllOthers for Reset, but
    /// sendRemoteWeaponUpdateData for the owner's SwitchFireMode. The old census did not
    /// establish the Reset's subject/recipient. True sends Reset only to viewers that have the
    /// player spawned; false restores the old owner-directed burst. The player's verdict after
    /// this one-variable run was that swaps improved while ADS did not yet improve.
    /// </summary>
    internal static readonly bool RemoteResetToObserversOnly =
        DefaultOn("H1Z1_SWAP_RESET_OBSERVERS_ONLY");

    /// <summary>
    /// Default ON after the one-variable 2026-09-06 click test; set
    /// H1Z1_SWAP_DEDUP_LOADOUT=0 to restore the preceding two-loadout burst exactly.
    /// The trace has two 660-byte 8704 packets with identical logged prefixes per draw;
    /// the offline full-burst check confirms equal payloads from this builder. The rifle gate is
    /// ~1265 ms, consistent with 2*EQUIP_MS(550)+UNEQUIP_MS(150); the baseline .380 gate
    /// was ~650 ms, consistent with 2*250+150. That timing relationship remains an
    /// observation, not a proven client mechanism. The player judged the resulting swap and ADS
    /// acceptable in game; the remaining ~1.25 s rifle posture gate matches the weapon animation,
    /// rather than the original abnormal 2-3 s symptom.
    /// ON removes only the repeated own loadout after full burst expansion, leaving item
    /// rows, both ability managers, both fire-mode updates and the ability bracket unchanged.
    /// OFF restores the previous full burst. Unequal snapshots are always retained.
    /// </summary>
    internal static readonly bool DeduplicateIdenticalLoadoutOnDraw =
        DefaultOn("H1Z1_SWAP_DEDUP_LOADOUT");

    private static bool DefaultOn(string variableName) =>
        (Environment.GetEnvironmentVariable(variableName) ?? "1")
            is not ("0" or "false" or "FALSE" or "off" or "OFF" or "no" or "NO");

    /// <summary>
    /// Every weapon in this character's loadout, in the reference implementation's order — the one entering the
    /// hand first, with <c>equipmentSlotId</c> 7; the rest stowed with 0. That is precisely the
    /// difference between the reference's two distinct captured Reset payloads (binoculars 7 / fists 0 and
    /// binoculars 0 / fists 7).
    ///
    /// <para>
    /// <b>Guid choice, and it is a deliberate divergence.</b> the reference implementation's remote-weapon guids
    /// (<c>0x30000000000000xx</c>) are a SEPARATE id space from the reference's item guids
    /// (<c>0x30000000000003xx</c>) — a second <c>generateGuid()</c> sequence. This server has no
    /// such second space and uses the ITEM guid for both the Reset and the
    /// <c>Update.SwitchFireMode</c> that follows it, so the two agree with each other, which is
    /// the invariant the client actually needs. Named in the report's open questions.
    /// </para>
    /// </summary>
    private static List<(ulong Guid, uint WeaponDefinitionId, byte EquipmentSlotId,
        uint FireGroupId, IReadOnlyList<uint> FireModeIds)> RemoteWeaponsOf(
            ZoneSession target, uint drawnSlot)
    {
        var arsenal =
            new List<(ulong, uint, byte, uint, IReadOnlyList<uint>)>(target.Loadout.Count);

        foreach ((uint slot, InventoryItem item) in target.Loadout)
        {
            if (!ZoneInventory.IsWeapon(item.ItemDefinitionId))
            {
                continue;
            }

            uint weaponDefinitionId = ZoneCombatWeapons.WeaponDefinitionIdFor(item.ItemDefinitionId);
            uint fireGroupId =
                ZoneWeaponDefinitions.Rows.TryGetValue(weaponDefinitionId, out var row)
                    ? row.FireGroupId
                    : 0;

            var entry = (
                item.Guid,
                weaponDefinitionId,
                slot == drawnSlot ? (byte)ZoneCharacterEquipment.SlotRHand : (byte)0,
                fireGroupId,
                ZoneWeaponDefinitions.FireModeIdsFor(fireGroupId));

            // The drawn weapon leads, exactly as it does on the reference wire.
            if (slot == drawnSlot)
            {
                arsenal.Insert(0, entry);
            }
            else
            {
                arsenal.Add(entry);
            }
        }

        return arsenal;
    }

    private static IEnumerable<ulong> DrawPairGuids(
        ZoneSession target, uint enteringSlot, uint leavingSlot)
    {
        if (target.Loadout.TryGetValue(enteringSlot, out InventoryItem? drawn)
            && ZoneInventory.IsWeapon(drawn.ItemDefinitionId))
        {
            yield return drawn.Guid;
        }

        if (leavingSlot != enteringSlot
            && target.Loadout.TryGetValue(leavingSlot, out InventoryItem? holstered)
            && ZoneInventory.IsWeapon(holstered.ItemDefinitionId))
        {
            yield return holstered.Guid;
        }
    }

    private static bool IsOwnLoadoutSlots(byte[] packet, ulong characterId) =>
        packet.Length >= 22
            && packet[0] == LoadoutBase
            && packet[1] == SetLoadoutSlotsSub
            && BitConverter.ToUInt64(packet, 2) == characterId;

    private static uint ItemInSlot(ZoneSession session, uint slot) =>
        slot != 0 && session.Loadout.TryGetValue(slot, out InventoryItem? item)
            ? item.ItemDefinitionId
            : 0;

    // =============================================================================================
    //
    //  INBOUND — melee, and the vehicle turbo that still belongs to ZoneMount.
    //
    // =============================================================================================

    /// <summary>
    /// <c>0xa1</c> inbound. Vehicle ability ids keep going to <see cref="ZoneMount.OnAbilities"/>,
    /// which owns the turbo; <c>InitAbility</c> / <c>UpdateAbility</c> for anything else is a
    /// MELEE swing and is resolved here.
    ///
    /// <para>
    /// Layout (abilities.ts, 1087): <c>InitAbility</c> is
    /// <c>u32 | u32 | u32 abilityId | u32 | u64 characterId | ...</c> and <c>UpdateAbility</c> is
    /// <c>u32 | u32 | u32 abilityId | u32 | u64 targetCharacterId | ...</c>, both with the
    /// ability id at wire offset 10. Both end with a null-terminated hit-location string
    /// (<c>"None"</c> in every one of the reference session's nine).
    /// </para>
    /// </summary>
    public static List<byte[]> OnAbilities(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (!Enabled || inner.Length < 2)
        {
            return ZoneMount.OnAbilities(session, inner);
        }

        byte sub = inner[1];

        if (sub != SubInitAbility && sub != SubUpdateAbility)
        {
            // UninitAbility inbound is the vehicle boost key coming up — ZoneMount's business.
            return ZoneMount.OnAbilities(session, inner);
        }

        if (inner.Length < 14)
        {
            Console.WriteLine(
                $"[ABILITY] {session.Remote} 0xa1 sub 0x{sub:x2} is {inner.Length} B — too short "
                    + "to carry an ability id. Dropped.");
            return [];
        }

        uint abilityId = BitConverter.ToUInt32(inner[10..14]);

        if (ZoneVehicles.IsTurboAbility(abilityId))
        {
            return ZoneMount.OnAbilities(session, inner);
        }

        AbilityState state = StateOf(session);
        string hitLocation = TrailingString(inner);

        if (sub == SubInitAbility)
        {
            state.MeleeInitMs = ZoneHeartbeat.ServerClockMs;
            state.MeleeHitLocation = hitLocation;

            Log.Debug(
                $"[ABILITY] {session.Remote} melee swing STARTED, ability {abilityId}, "
                    + $"hitLocation=\"{hitLocation}\"");
            return [];
        }

        // UpdateAbility. The reference's comment: it arrives twice per melee hit — once on the
        // click and once on the actual collision — and only the SECOND one is the hit. It refuses
        // to act on an update with no init before it (abilitiesmanager.ts:194-200), and so does
        // this.
        if (state.MeleeInitMs == 0)
        {
            Log.Debug(
                $"[ABILITY] {session.Remote} UpdateAbility {abilityId} with no InitAbility before "
                    + "it — ignored, exactly as abilitiesmanager.processAbilityUpdate does");
            return [];
        }

        state.MeleeInitMs = 0;
        state.MeleeSwings++;

        string where = hitLocation.Length > 0 ? hitLocation : state.MeleeHitLocation;
        state.MeleeHitLocation = string.Empty;

        if (!MeleeDamage)
        {
            Console.WriteLine(
                $"[ABILITY] {session.Remote} melee hit (ability {abilityId}, \"{where}\") — "
                    + "NOT applied, ZoneAbilities.MeleeDamage is off");
            return [];
        }

        ZoneCombat.MeleeSwing(session, abilityId, where);
        return [];
    }

    /// <summary>
    /// The null-terminated hit-location string both ability packets end with. Read from the END
    /// rather than by offset: the two packets have different fixed prefixes and the 1087 layout of
    /// the middle is not settled, but the trailer is unambiguous — a u32 length then that many
    /// bytes, last in the packet.
    /// </summary>
    private static string TrailingString(ReadOnlySpan<byte> inner)
    {
        if (inner.Length < 5)
        {
            return string.Empty;
        }

        for (int lengthAt = inner.Length - 5; lengthAt >= 2; lengthAt--)
        {
            uint length = BitConverter.ToUInt32(inner[lengthAt..(lengthAt + 4)]);

            if (length == 0 || length > 32 || lengthAt + 4 + (int)length != inner.Length)
            {
                continue;
            }

            ReadOnlySpan<byte> text = inner.Slice(lengthAt + 4, (int)length);
            bool printable = true;

            foreach (byte b in text)
            {
                if (b < 0x20 || b > 0x7e)
                {
                    printable = false;
                    break;
                }
            }

            if (printable)
            {
                return System.Text.Encoding.ASCII.GetString(text);
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// <b>ROUND 26 — the local client's weapon initialisation, which this server has never sent.</b>
    ///
    /// <para>
    /// Round 25 gave the client its ability manager and its projectile table and the trigger still
    /// did nothing. Diffing the 20:43 click test against the reference session packet for packet
    /// says the remaining gap is not in what we send ABOUT the weapon — the <c>ItemAdd</c> tail
    /// (fire group + ammo slot), <c>Loadout.SetLoadoutSlots</c>, <c>SetCharacterEquipmentSlot</c>
    /// and the ability manager are all structurally identical to the reference's. It is in what
    /// the reference sends about the PLAYER, once, at world entry:
    /// </para>
    /// <code>
    ///   OnFullCharacterDataRequest (character.ts:2058-2100), in this order:
    ///     for every WEAPON in the loadout:
    ///        Weapon.Weapon{RemoteWeapon.Update / Update.SwitchFireMode 0,0}   <-- to the OWNER
    ///        // its own comment: "needed so all weapons replicate reload and projectile impact"
    ///     Character.WeaponStance { characterId = OWN, stance }                <-- to the OWNER
    /// </code>
    ///
    /// <para>
    /// <b>The counts settle it.</b> In the reference's eight minutes the local client received
    /// exactly ONE <c>Character.WeaponStance</c> (<c>0f 20</c>, 14 bytes, its own character id,
    /// stance 1) and then sent <b>26</b> of its own as it aimed and hip-fired. In our 20:43
    /// session this server sent <b>zero</b> and the client sent <b>zero</b> — its weapon-stance
    /// state machine never started. A client that never leaves stance 0 never enters a fire state,
    /// which is exactly the observed symptom: two <c>AimBlockedNotify</c> packets naming our
    /// weapon guid (so the weapon IS bound) and then nothing at all — no
    /// <c>FireStateUpdate</c>, no <c>ReloadRequest</c>, no stance.
    /// </para>
    ///
    /// <para>
    /// <b>What this rules OUT, from the reference's own bytes</b>, so the next reader does not
    /// re-test them: an empty magazine is NOT the gate (the reference held the same AK-47 at
    /// <c>ammoSlots=[0]</c> from 19:38:38 onward and kept firing and reloading); no "weapon ready"
    /// packet exists (the reference sends NOTHING between the draw and the first shot — no
    /// <c>AddFireGroup</c>, no <c>SetFireMode</c>, no ammo <c>ItemUpdate</c>, no
    /// <c>Effect.AddEffect</c>); and the ability id for a gun is legitimately 0 in both servers.
    /// </para>
    ///
    /// <para>
    /// The stance is re-asserted on every draw until the client answers with one of its own, and
    /// then never again — <see cref="AbilityState.ClientToldUsStance"/>. That is self-limiting: if
    /// the stance was the gate, the client speaks once and this stops; if it was not, this costs
    /// 14 bytes per hotbar press and the log says so.
    /// </para>
    /// </summary>
    private static List<byte[]> FullCharacterWeaponInit(ZoneSession target, AbilityState state)
    {
        var burst = new List<byte[]>(4);
        int weapons = 0;

        // Every weapon in the loadout, not just the drawn one. The reference loops the whole
        // loadout here and says why: without it, a weapon the player has not drawn yet will not
        // replicate its reload or its projectile impact when they do.
        foreach (KeyValuePair<uint, InventoryItem> slot in target.Loadout.OrderBy(e => e.Key))
        {
            if (!ZoneInventory.IsWeapon(slot.Value.ItemDefinitionId))
            {
                continue;
            }

            burst.Add(ZoneCombatWire.RemoteWeaponUpdate(
                unchecked((uint)ZoneHeartbeat.ServerClockMs),
                target.TransientId,
                ZoneCombatWire.UpdateSwitchFireMode,
                slot.Value.Guid,
                [0x00, 0x00]));
            weapons++;
        }

        byte[] stance = ZoneFullEntity.WeaponStance(
            target.Character.CharacterId, InitialWeaponStance);
        burst.Add(stance);
        state.StancesSent++;

        byte[] manager = SetActivatableAbilityManager(target);
        burst.Add(manager);
        state.ManagersSent++;

        Console.WriteLine(
            $"[ABILITY] {target.Remote} FIRE-GATE INIT — {weapons} weapon(s) announced with "
                + $"Update.SwitchFireMode, Character.WeaponStance({InitialWeaponStance}) "
                + $"{stance.Length} B for THIS player (the packet the 20:43 session never got, and "
                + "the reason its client never left stance 0), Abilities.SetActivatableAbilityManager "
                + $"{manager.Length} B / {target.Loadout.Count} loadout occupant(s). "
                + "OnFullCharacterDataRequest's order, character.ts:2088-2100.");

        return burst;
    }

    /// <summary>
    /// The stance the reference initialises the local client with — <c>01</c>, from the single
    /// <c>0f 20</c> it sends at world entry (<c>0f20 6cfcb9a7b430ab61 01000000</c>).
    /// </summary>
    internal const uint InitialWeaponStance = 1;

    /// <summary>Called by <see cref="ZoneCombat.OnWeaponStance"/> the first time the client sends
    /// a stance of its own — which is the proof that its weapon state machine is running, and the
    /// signal to stop re-asserting.</summary>
    internal static void NoteClientStance(ZoneSession session, uint stance)
    {
        AbilityState state = StateOf(session);

        if (state.ClientToldUsStance)
        {
            return;
        }

        state.ClientToldUsStance = true;

        Console.WriteLine(
            $"[ABILITY] {session.Remote} FIRE-GATE OPEN — the client sent its FIRST "
                + $"Character.WeaponStance (stance={stance}) after {state.StancesSent} "
                + "server-side initialisation(s). Its weapon state machine is running; the stance "
                + "re-assert stops here.");
    }

    // =============================================================================================
    //
    //  SELF-CHECK — against the reference session's own bytes.
    //
    // =============================================================================================

    /// <summary>
    /// The reference server's own <c>a1 05</c>, captured 2026-08-21 19:37:15.095, 315 bytes, for a
    /// character carrying: fists (85) in slot 7, an AK (2229) in slot 1, a shotgun-class item
    /// (1373) in slot 3, and four wearables. Nine entries.
    /// </summary>
    private const string ReferenceManagerHex =
        "a105090000000100000001000000010000007cf410007cf41000000000000200000053000000"
        + "4001000000010000000100000000000000000000000000000002000000b50800004003000000"
        + "0100000001000000000000000000000000000000020000005d05000040070000000100000002"
        + "000000eef41000eef410000000000075f4100075f41000000000000200000055000000400a00"
        + "000001000000010000000000000000000000000000000200000028080000400b000000010000"
        + "0001000000000000000000000000000000020000007a080000400d0000000100000001000000"
        + "00000000000000000000000002000000a1080000400e00000001000000010000000000000000"
        + "0000000000000002000000810800004019000000010000000100000000000000000000000000"
        + "000002000000f905000040";

    /// <summary>The reference's own <c>a1 03</c> for the fists ability, same session.</summary>
    private const string ReferenceUninitHex = "a1030400000075f4100003000000";

    /// <summary>
    /// Offline, no socket. Rebuilds the reference session's manager packet from the reference
    /// session's own loadout and demands its bytes back, then the uninit packet.
    /// </summary>
    public static bool SelfCheck()
    {
        var failures = new List<string>();

        byte[] uninit = UninitAbility(1_111_157);
        byte[] expectedUninit = Convert.FromHexString(ReferenceUninitHex);

        if (!uninit.AsSpan().SequenceEqual(expectedUninit))
        {
            failures.Add(
                $"UninitAbility(1111157) is {Convert.ToHexString(uninit).ToLowerInvariant()}, the "
                    + $"reference's is {ReferenceUninitHex}");
        }

        // The reference session's loadout, slot -> item, read straight out of the itemDefinitionId
        // field of each of the nine entries in its own 315-byte packet.
        var loadout = new Dictionary<uint, InventoryItem>
        {
            [1] = Item(2229),   // AK-47
            [3] = Item(1373),   // shotgun-class
            [7] = Item(85),     // FISTS — the entry this whole packet exists for
            [10] = Item(2088),
            [11] = Item(2170),
            [13] = Item(2209),
            [14] = Item(2177),
            [25] = Item(1529),
        };

        byte[] manager = SetActivatableAbilityManager(loadout);
        byte[] expectedManager = Convert.FromHexString(ReferenceManagerHex);

        if (!manager.AsSpan().SequenceEqual(expectedManager))
        {
            failures.Add(
                $"SetActivatableAbilityManager is {manager.Length} B and does not match the "
                    + $"reference server's own {expectedManager.Length}-byte packet for the same "
                    + $"loadout. ours={Convert.ToHexString(manager).ToLowerInvariant()}");
        }

        // The fists entry is the one the whole packet exists for, so it is checked by hand rather
        // than only by total length: slot 7, two array elements, 1111278 then 1111157, item 85.
        int fistsAt = IndexOfEntry(manager, slot: 7);

        if (fistsAt < 0)
        {
            failures.Add("no loadout-slot-7 (FISTS) entry in the manager");
        }
        else
        {
            uint elements = BitConverter.ToUInt32(manager, fistsAt + 8);
            uint first = BitConverter.ToUInt32(manager, fistsAt + 12);
            uint second = BitConverter.ToUInt32(manager, fistsAt + 24);

            if (elements != 2 || first != FistsExtraAbilityId || second != 1_111_157)
            {
                failures.Add(
                    $"the FISTS entry is {elements} element(s) [{first}, {second}] — the "
                        + $"reference's is 2 [{FistsExtraAbilityId}, 1111157]. If `second` is 0 "
                        + "the 2017 item sheet is being read instead of the 2016 one.");
            }
        }

        Console.WriteLine(
            failures.Count == 0
                ? $"[ABILITY] self-check: SetActivatableAbilityManager {manager.Length} B / 9 "
                    + "entries and UninitAbility 14 B are byte-identical to the reference "
                    + "server's own 2026-08-21 19:37 session packets; fists ability 1111157 from "
                    + $"the 2016 item sheet. Enabled={Enabled} SendManager={SendManager} "
                    + $"MeleeDamage={MeleeDamage}."
                : $"[ABILITY] self-check FAILED, {failures.Count} problem(s)");

        foreach (string f in failures)
        {
            Console.WriteLine($"[ABILITY]   FAIL {f}");
        }

        return failures.Count == 0;
    }

    private static InventoryItem Item(uint itemDefinitionId) => new()
    {
        ItemDefinitionId = itemDefinitionId,
        Guid = 0x3000000000000000UL | itemDefinitionId,
        ContainerSlotId = 0,
    };

    /// <summary>Byte offset of the entry for <paramref name="slot"/>, or -1. Walks the packet
    /// rather than assuming a fixed stride: the fists entry is 12 bytes longer than the rest.</summary>
    private static int IndexOfEntry(byte[] manager, uint slot)
    {
        if (manager.Length < 6)
        {
            return -1;
        }

        uint count = BitConverter.ToUInt32(manager, 2);
        int at = 6;

        for (uint i = 0; i < count && at + 8 <= manager.Length; i++)
        {
            uint entrySlot = BitConverter.ToUInt32(manager, at);
            uint elements = BitConverter.ToUInt32(manager, at + 8);
            int size = 12 + ((int)elements * 12) + 9;

            if (entrySlot == slot)
            {
                return at;
            }

            at += size;
        }

        return -1;
    }
}
