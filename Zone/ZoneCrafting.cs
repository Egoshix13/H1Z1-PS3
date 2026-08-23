using System.Net;
using LoginServer.Data;
using LoginServer.Login;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// The KOTK 1087 crafting loop. The client is already given these six rows in
/// <c>Recipe.RecipeBase</c>; this handles the <c>Command.RecipeStart</c> request that was formerly
/// logged and discarded.
///
/// <para>
/// Wire authority is the local 1087 schema: <c>09 1a 00 | u32 recipeId | u32 count</c>. Recipe
/// contents are the byte-decoded RecipeBase captured from the reference server. Every craft takes
/// one second, multiplied by the requested count, and spends nothing until the visible
/// <c>d0 02 CharacterState.InteractionStart</c> bar finishes.
/// </para>
/// </summary>
internal static class ZoneCrafting
{
    internal const ushort RecipeStartSub = 0x001a;

    internal const int MillisecondsPerCraft = 1_000;

    private const int MaxCraftCount = 100;

    private const double CancelRadiusUnits = 1.0;

    internal const bool Enabled = true;

    internal readonly record struct Ingredient(uint ItemDefinitionId, int Count, string Name);

    internal sealed record Recipe(
        uint Id,
        string Name,
        int ResultCount,
        Ingredient[] Ingredients);

    /// <summary>The exact six recipes in the captured 936-byte RecipeBase.</summary>
    internal static readonly IReadOnlyDictionary<uint, Recipe> Recipes =
        new Dictionary<uint, Recipe>
        {
            [2125] = new(
                2125,
                "Satchel",
                1,
                [new(23, 6, "Scrap of Cloth")]),
            [1434] = new(
                1434,
                "Flaming Arrow",
                5,
                [
                    new(14, 1, "Molotov Cocktail"),
                    new(112, 5, "Wooden Arrow"),
                    new(134, 1, "Duct Tape"),
                    new(1511, 5, "12 Gauge Buckshot Shell"),
                ]),
            [3378] = new(
                3378,
                "Makeshift Armor",
                1,
                [
                    new(134, 1, "Duct Tape"),
                    new(3499, 2, "Armor Scrap"),
                    new(3500, 4, "Composite Fabric"),
                ]),
            [138] = new(
                138,
                "Explosive Arrow",
                5,
                [
                    new(65, 1, "M67 Frag Grenade"),
                    new(112, 5, "Wooden Arrow"),
                    new(134, 1, "Duct Tape"),
                    new(1511, 12, "12 Gauge Buckshot Shell"),
                ]),
            [3375] = new(
                3375,
                "Procoagulant",
                1,
                [
                    new(2423, 10, "Field Bandage"),
                    new(2424, 1, "Tactical First Aid Kit"),
                ]),
            [2423] = new(
                2423,
                "Field Bandage",
                1,
                [new(23, 2, "Scrap of Cloth")]),
        };

    private sealed class PendingCraft
    {
        public required Recipe Recipe { get; init; }

        public required int Count { get; init; }

        public required int DurationMs { get; init; }

        public required long DueAtMs { get; init; }

        public required float StartX { get; init; }

        public required float StartY { get; init; }

        public required float StartZ { get; init; }
    }

    private static readonly Dictionary<ZoneSession, PendingCraft> Pending = [];

    internal static int Running => Pending.Count;

    internal static bool IsCrafting(ZoneSession session) => Pending.ContainsKey(session);

    /// <summary>Parses and starts one real client RecipeStart request.</summary>
    internal static List<byte[]> Handle(ZoneSession session, ReadOnlySpan<byte> inner)
    {
#pragma warning disable CS0162 // const off-switch
        if (!Enabled)
        {
            return [];
        }
#pragma warning restore CS0162

        if (inner.Length != 11)
        {
            Console.WriteLine(
                $"[CRAFT] {session.Remote} malformed RecipeStart: {inner.Length} bytes, expected 11");
            return [ZoneAdmin.TextAlert("That crafting request was malformed.")];
        }

        uint recipeId = BitConverter.ToUInt32(inner[3..7]);
        uint rawCount = BitConverter.ToUInt32(inner[7..11]);

        if (!Recipes.TryGetValue(recipeId, out Recipe? recipe))
        {
            Console.WriteLine(
                $"[CRAFT] {session.Remote} unknown recipe {recipeId}, request refused");
            return [ZoneAdmin.TextAlert($"Unknown crafting recipe {recipeId}.")];
        }

        if (rawCount > MaxCraftCount)
        {
            Console.WriteLine(
                $"[CRAFT] {session.Remote} {recipe.Name} count {rawCount} exceeds "
                    + $"the safety limit {MaxCraftCount}");
            return [ZoneAdmin.TextAlert($"Craft at most {MaxCraftCount} at a time.")];
        }

        // The reference treats the client's default zero as one craft.
        int count = rawCount == 0 ? 1 : (int)rawCount;

        if (!HasIngredients(session, recipe, count, out string missing))
        {
            Console.WriteLine(
                $"[CRAFT] {session.Remote} cannot craft {recipe.Name} x{count}: {missing}");
            return [ZoneAdmin.TextAlert($"Cannot craft {recipe.Name}: {missing}.")];
        }

        int duration = checked(MillisecondsPerCraft * count);
        Pending[session] = new PendingCraft
        {
            Recipe = recipe,
            Count = count,
            DurationMs = duration,
            DueAtMs = ZoneHeartbeat.ServerClockMs + duration,
            StartX = session.PlayerX,
            StartY = session.PlayerY,
            StartZ = session.PlayerZ,
        };

        uint nameId = GameData.ItemColumn(recipe.Id, "NAME_ID", 0);

        Console.WriteLine(
            $"[CRAFT] {session.Remote} begins {recipe.Name} x{count} — {duration} ms cast, "
                + $"result {recipe.Id} x{recipe.ResultCount * count}; ingredients remain carried "
                + "until completion");

        return [
            ZoneMedical.InteractionStart(
                session.Character.CharacterId,
                duration,
                nameId,
                animationId: 0),
        ];
    }

    /// <summary>Finishes due crafts and cancels a craft when its owner moves away.</summary>
    internal static void Pump(ZoneSession session)
    {
        if (!Pending.TryGetValue(session, out PendingCraft? craft))
        {
            return;
        }

        double dx = session.PlayerX - craft.StartX;
        double dy = session.PlayerY - craft.StartY;
        double dz = session.PlayerZ - craft.StartZ;

        if (Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz)) > CancelRadiusUnits)
        {
            Cancel(session, "moved away");
            return;
        }

        if (ZoneHeartbeat.ServerClockMs < craft.DueAtMs)
        {
            return;
        }

        foreach (byte[] packet in CompleteInto(session, craft))
        {
            ZonePacketHandler.PushTo(session, [packet]);
        }
    }

    /// <summary>Self-test seam: complete a pending craft without waiting for the clock.</summary>
    internal static List<byte[]> CompleteNow(ZoneSession session) =>
        Pending.TryGetValue(session, out PendingCraft? craft)
            ? CompleteInto(session, craft)
            : [];

    private static List<byte[]> CompleteInto(ZoneSession session, PendingCraft pending)
    {
        Pending.Remove(session);

        var packets = new List<byte[]>();
        int crafted = 0;
        string refusal = string.Empty;

        // Process one recipe unit at a time. A multi-craft can therefore finish as many units as
        // fit without consuming the ingredients for a result the player has no room to receive.
        for (int unit = 0; unit < pending.Count; unit++)
        {
            if (!HasIngredients(session, pending.Recipe, 1, out string missing))
            {
                refusal = missing;
                break;
            }

            if (!HasRoomAfterRemovingInputs(session, pending.Recipe))
            {
                refusal = "not enough inventory space for the result";
                break;
            }

            if (!RemoveIngredients(
                    session,
                    pending.Recipe,
                    out List<byte[]> removal,
                    out List<(uint Definition, int Count)> removed))
            {
                packets.AddRange(removal);
                packets.AddRange(Restore(session, removed));
                refusal = "an ingredient moved before the craft completed";
                break;
            }

            if (!ZoneInventory.TryGrant(
                    session,
                    pending.Recipe.Id,
                    pending.Recipe.ResultCount,
                    out List<byte[]> grant))
            {
                // This should be unreachable after the pure bulk preflight. Restore every input
                // and send the remove/add reconciliation so an unexpected data row cannot eat it.
                packets.AddRange(removal);
                packets.AddRange(grant);
                packets.AddRange(Restore(session, removed));
                refusal = "the result could not be placed; ingredients were restored";
                break;
            }

            packets.AddRange(removal);

            bool loadoutResult =
                grant.Any(p => p.Length >= 2 && p[0] == 0x87 && p[1] == 0x04);

            if (loadoutResult)
            {
                packets.Add(
                    ZoneLoot.RewardNotification(
                        pending.Recipe.Id,
                        pending.Recipe.ResultCount));
            }

            packets.AddRange(grant);

            if (!loadoutResult)
            {
                packets.Add(
                    ZoneLoot.RewardNotification(
                        pending.Recipe.Id,
                        pending.Recipe.ResultCount));
            }

            crafted++;
        }

        // Always release the client's one-at-a-time HUD timer, including partial/refused crafts.
        packets.Add(ZoneLoot.InteractionStop(session.Character.CharacterId));

        if (crafted != pending.Count)
        {
            packets.Add(
                ZoneAdmin.TextAlert(
                    crafted == 0
                        ? $"Could not craft {pending.Recipe.Name}: {refusal}."
                        : $"Crafted {crafted} of {pending.Count} {pending.Recipe.Name}: {refusal}."));
        }

        Console.WriteLine(
            $"[CRAFT] {session.Remote} completed {pending.Recipe.Name}: {crafted}/"
                + $"{pending.Count} craft(s), result {pending.Recipe.Id} x"
                + $"{crafted * pending.Recipe.ResultCount}, {packets.Count} packet(s)"
                + (refusal.Length == 0 ? string.Empty : $", stopped because {refusal}"));

        return packets;
    }

    private static bool HasIngredients(
        ZoneSession session, Recipe recipe, int crafts, out string missing)
    {
        foreach (Ingredient ingredient in recipe.Ingredients)
        {
            long need = (long)ingredient.Count * crafts;
            long have = ZoneInventory.AllItems(session)
                .Where(i => i.ItemDefinitionId == ingredient.ItemDefinitionId)
                .Sum(i => (long)i.Count);

            if (have < need)
            {
                missing = $"need {ingredient.Name} x{need}, have x{have}";
                return false;
            }
        }

        missing = string.Empty;
        return true;
    }

    private static bool RemoveIngredients(
        ZoneSession session,
        Recipe recipe,
        out List<byte[]> packets,
        out List<(uint Definition, int Count)> removed)
    {
        packets = [];
        removed = [];

        foreach (Ingredient ingredient in recipe.Ingredients)
        {
            int left = ingredient.Count;
            List<InventoryItem> sources = ZoneInventory.AllItems(session)
                .Where(i => i.ItemDefinitionId == ingredient.ItemDefinitionId)
                .ToList();

            foreach (InventoryItem source in sources)
            {
                if (left == 0)
                {
                    break;
                }

                int take = Math.Min(left, source.Count);

                if (!ZoneInventory.TryRemove(
                        session,
                        source.Guid,
                        take,
                        out List<byte[]> oneRemoval))
                {
                    return false;
                }

                packets.AddRange(oneRemoval);
                removed.Add((ingredient.ItemDefinitionId, take));
                left -= take;
            }

            if (left != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static List<byte[]> Restore(
        ZoneSession session, IEnumerable<(uint Definition, int Count)> removed)
    {
        var packets = new List<byte[]>();

        foreach (IGrouping<uint, (uint Definition, int Count)> group in
                 removed.GroupBy(r => r.Definition))
        {
            int count = group.Sum(r => r.Count);

            if (ZoneInventory.TryGrant(session, group.Key, count, out List<byte[]> restored))
            {
                packets.AddRange(restored);
            }
        }

        return packets;
    }

    /// <summary>
    /// Pure capacity check for one recipe unit after its bag-held inputs disappear. Wearable
    /// results with an empty slot cost no bag bulk because the real grant auto-equips them.
    /// </summary>
    private static bool HasRoomAfterRemovingInputs(ZoneSession session, Recipe recipe)
    {
        (int used, int max) = ZoneInventory.Bulk(session);
        long released = 0;

        foreach (Ingredient ingredient in recipe.Ingredients)
        {
            int left = ingredient.Count;
            uint bulk = GameData.ItemColumn(ingredient.ItemDefinitionId, "BULK", 1);

            foreach (InventoryItem item in session.Inventory
                         .Where(i => i.ItemDefinitionId == ingredient.ItemDefinitionId))
            {
                int take = Math.Min(left, item.Count);
                released += (long)take * bulk;
                left -= take;

                if (left == 0)
                {
                    break;
                }
            }
        }

        long resultBulk = ResultCanUseLoadoutAfterInputs(session, recipe)
            ? 0
            : (long)GameData.ItemColumn(recipe.Id, "BULK", 1) * recipe.ResultCount;

        return used - released + resultBulk <= max;
    }

    private static bool ResultCanUseLoadoutAfterInputs(ZoneSession session, Recipe recipe)
    {
        // The two equippable recipe results. Their inputs cannot occupy these slots.
        if (recipe.Id is 2125 or 3378)
        {
            uint slot = ZoneInventory.LoadoutSlotForPublic(recipe.Id);

            return slot != 0
                && (!session.Loadout.TryGetValue(slot, out InventoryItem? sitting)
                    || sitting.Projected);
        }

        uint quickSlot = ZoneQuickSlots.SlotFor(session, recipe.Id);
        if (quickSlot == 0)
        {
            return false;
        }

        if (!session.Loadout.TryGetValue(quickSlot, out InventoryItem? occupant))
        {
            return true;
        }

        if (occupant.ItemDefinitionId == recipe.Id
            && occupant.Count + recipe.ResultCount <= ZoneInventory.MaxStackSize(recipe.Id))
        {
            return true;
        }

        Ingredient? consumed = recipe.Ingredients.FirstOrDefault(
            i => i.ItemDefinitionId == occupant.ItemDefinitionId);

        if (consumed is null)
        {
            return false;
        }

        int bagFirst = session.Inventory
            .Where(i => i.ItemDefinitionId == occupant.ItemDefinitionId)
            .Sum(i => i.Count);
        int takenFromLoadout = Math.Max(0, consumed.Value.Count - bagFirst);

        return takenFromLoadout >= occupant.Count;
    }

    internal static void Cancel(ZoneSession session, string why)
    {
        if (!Pending.Remove(session, out PendingCraft? craft))
        {
            return;
        }

        Console.WriteLine(
            $"[CRAFT] {session.Remote} {craft.Recipe.Name} cancelled — {why}; no ingredients spent");
        ZonePacketHandler.PushTo(
            session,
            [ZoneLoot.InteractionStop(session.Character.CharacterId)]);
    }

    internal static void CancelOnFire(ZoneSession session) => Cancel(session, "fired a weapon");

    internal static void ResetFor(ZoneSession session) => Pending.Remove(session);

    // ---- offline regression ------------------------------------------------------------------

    internal static int SelfCheck()
    {
        Pending.Clear();
        int failures = 0;

        int Check(bool ok, string what, string detail)
        {
            Console.WriteLine(
                ok
                    ? $"[CRAFT-TEST] ✅ {what} — {detail}"
                    : $"[CRAFT-TEST] ⚠️ {what} — {detail}");
            return ok ? 0 : 1;
        }

        failures += Check(
            Recipes.Count == 6,
            "the handler owns exactly the six advertised recipes",
            string.Join(", ", Recipes.Keys.OrderBy(id => id)));

        int index = 0;
        foreach (Recipe recipe in Recipes.Values.OrderBy(r => r.Id))
        {
            ZoneSession session = FakeSession(47_000 + index, 0x7000_0000_0000_0000UL + (uint)index);
            session.WorldReleased = true;
            session.ClientIsReadyCount = 2;
            session.HasPlayerPosition = true;
            _ = ZoneInventory.InitializeContainers(session);
            // Crafting cases supply their exact ingredients below. The production starter's four
            // Field Bandages are unrelated fixture state and otherwise look like both pre-existing
            // output (recipe 2423) and an extra ingredient (recipe 3375).
            session.Loadout.Remove(ZoneQuickSlots.QuickSlotQ);
            AddIngredients(session, recipe, crafts: 1);

            int before = recipe.Ingredients.Sum(i => i.Count);
            List<byte[]> started = ZonePacketHandler.HandleZonePacketForTest(
                session,
                RecipeRequest(recipe.Id, 1));

            bool bar = started is { Count: 1 }
                && started[0] is [0xd0, 0x02, ..]
                && BitConverter.ToUInt32(started[0].AsSpan(10, 4)) == MillisecondsPerCraft;
            bool untouched = recipe.Ingredients.Sum(i => TotalOf(session, i.ItemDefinitionId)) == before;

            failures += Check(
                bar && untouched && IsCrafting(session),
                $"{recipe.Name} starts a 1,000 ms bar without spending ingredients",
                $"bar={bar}, untouched={untouched}, pending={IsCrafting(session)}");

            List<byte[]> completed = CompleteNow(session);
            int result = TotalOf(session, recipe.Id);
            bool spent = recipe.Ingredients.All(i => TotalOf(session, i.ItemDefinitionId) == 0);
            bool stopped = completed.Any(p => p is [0xd0, 0x03, ..]);

            failures += Check(
                result == recipe.ResultCount && spent && stopped && !IsCrafting(session),
                $"{recipe.Name} spends its exact components and grants x{recipe.ResultCount}",
                $"result x{result}, spent={spent}, stop={stopped}, packets={completed.Count}");

            index++;
        }

        ZoneSession multi = FakeSession(47_100, 0x7000_0000_0000_0100UL);
        multi.WorldReleased = true;
        multi.ClientIsReadyCount = 2;
        _ = ZoneInventory.InitializeContainers(multi);
        multi.Loadout.Remove(ZoneQuickSlots.QuickSlotQ);
        AddIngredients(multi, Recipes[2423], crafts: 2);

        List<byte[]> multiStart = ZonePacketHandler.HandleZonePacketForTest(
            multi,
            RecipeRequest(2423, 2));
        List<byte[]> multiDone = CompleteNow(multi);

        failures += Check(
            multiStart is { Count: 1 }
                && BitConverter.ToUInt32(multiStart[0].AsSpan(10, 4)) == 2_000
                && TotalOf(multi, 2423) == 2
                && ZoneInventory.MaxStackSize(2423) == 9999
                && multiDone.Any(p => p is [0xd0, 0x03, ..]),
            "count=2 takes 2,000 ms and grants two stackable Field Bandages",
            $"duration={(multiStart.Count == 0 ? 0 : BitConverter.ToUInt32(multiStart[0].AsSpan(10, 4)))}, "
                + $"result x{TotalOf(multi, 2423)}, cap={ZoneInventory.MaxStackSize(2423)}");

        ZoneSession empty = FakeSession(47_101, 0x7000_0000_0000_0101UL);
        List<byte[]> refused = ZonePacketHandler.HandleZonePacketForTest(
            empty,
            RecipeRequest(3378, 1));

        failures += Check(
            refused is [[0x11, 0x31, 0x00, ..]] && !IsCrafting(empty),
            "missing ingredients refuse before a bar starts",
            $"{refused.Count} TextAlert packet(s), pending={IsCrafting(empty)}");

        Pending.Clear();
        return failures;
    }

    private static void AddIngredients(ZoneSession session, Recipe recipe, int crafts)
    {
        int slot = session.Inventory.Count + 1;

        foreach (Ingredient ingredient in recipe.Ingredients)
        {
            session.Inventory.Add(
                new InventoryItem
                {
                    ItemDefinitionId = ingredient.ItemDefinitionId,
                    Guid = 0x7100_0000_0000_0000UL + (uint)slot,
                    ContainerSlotId = (uint)slot,
                    Count = ingredient.Count * crafts,
                });
            slot++;
        }
    }

    private static int TotalOf(ZoneSession session, uint itemDefinitionId) =>
        ZoneInventory.AllItems(session)
            .Where(i => i.ItemDefinitionId == itemDefinitionId)
            .Sum(i => i.Count);

    private static byte[] RecipeRequest(uint recipeId, uint count)
    {
        byte[] packet = new byte[11];
        packet[0] = 0x09;
        BitConverter.TryWriteBytes(packet.AsSpan(1, 2), RecipeStartSub);
        BitConverter.TryWriteBytes(packet.AsSpan(3, 4), recipeId);
        BitConverter.TryWriteBytes(packet.AsSpan(7, 4), count);
        return packet;
    }

    private static ZoneSession FakeSession(int port, ulong characterId)
    {
        var soe = new SoeSession(
            new IPEndPoint(IPAddress.Loopback, port),
            sessionId: (uint)port,
            protocolName: "ExternalGatewayApi_3",
            SessionParameters.Default,
            useEncryption: false);

        return new ZoneSession(
            soe,
            new PlayerCharacter { CharacterId = characterId, Name = $"Crafter{port}" });
    }
}
