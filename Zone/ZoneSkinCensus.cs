using LoginServer.Data;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 25 — THE GREY CENSUS.</b> For every id a player can end up WEARING, what the client
/// will actually draw, and whether it will be grey.
///
/// <para>
/// Rounds 22-24 each answered half of "why is it grey" and each half was true: round 22 said
/// coverage (an item with no appearance row has no tint by any route), round 24 said the group had
/// to be resolved for ground pickups too. Neither could say what happens to an item that HAS a row:
/// which of its rows the client picks for THIS body, whether that row's mesh is the mesh we sent,
/// and whether that row's shader parameter group carries a real pattern or the untinted
/// <c>white.dds</c> / <c>grey.dds</c> pair. Those three questions are the whole of what the user
/// sees, and this file answers them per id, at boot, from the packet that is about to go out.
/// </para>
/// <para>
/// It is a census, not a gate: it changes no byte. Everything it reports has been reported by a
/// click-test before, at the cost of a session.
/// </para>
/// </summary>
internal static class ZoneSkinCensus
{
    /// <summary>The two texture names that ARE "no tint applied" — the client's own defaults for a
    /// tintable mesh with nothing to composite.</summary>
    private static bool IsUntinted(string texture) =>
        texture.Length == 0
            || string.Equals(texture, "white.dds", StringComparison.OrdinalIgnoreCase)
            || string.Equals(texture, "grey.dds", StringComparison.OrdinalIgnoreCase)
            || string.Equals(texture, "gray.dds", StringComparison.OrdinalIgnoreCase);

    /// <summary>What this server will do with one item on one body.</summary>
    internal readonly record struct Verdict(
        uint Item,
        uint Gender,
        string MeshWeSend,
        uint Row,
        string MeshTheRowNames,
        uint Group,
        string DecalTint,
        string TilingTint,
        string Problem);

    /// <summary>
    /// Resolve one item against one body exactly the way the client will: take the rows this
    /// server transmits for it, keep the ones whose <c>GENDER_ID</c> matches the body, and read the
    /// first survivor's <c>MODEL_ID</c> and <c>SHADER_PARAMETER_GROUP_ID</c>.
    /// </summary>
    internal static Verdict Resolve(uint itemDefinitionId, uint gender, string meshWeSend)
    {
        uint[] rows = ZoneDynamicAppearance.ShaderGroupsByItem.TryGetValue(
            itemDefinitionId, out uint[]? all)
            ? all
            : [];

        // The hood branch runs on the wire, so it has to run here too or the census describes a
        // packet nobody sends.
        (string wire, _, uint[] group) = ZoneCharacterEquipment.WireOf(
            new EquipmentAttachment(3, itemDefinitionId, itemDefinitionId, meshWeSend), gender);

        if (rows.Length != 4)
        {
            group = rows;
            wire = meshWeSend;
        }

        bool tintable = wire.Contains("Tint", StringComparison.OrdinalIgnoreCase);

        if (group.Length == 0)
        {
            return new Verdict(
                itemDefinitionId, gender, wire, 0, string.Empty, 0, string.Empty, string.Empty,
                tintable
                    ? "NO APPEARANCE ROW and the mesh is tintable — it composites white.dds / "
                        + "grey.dds, i.e. GREY"
                    : string.Empty);
        }

        // WHICH ROW THE CLIENT PICKS, and it is not "the first one that matches".
        //
        // Measured, not assumed. Item 3405's four rows arrive as
        // [1081 gender 2, 1082 gender 1, 1597 gender 0, 1598 gender 0]; the first row that MATCHES
        // a male body is 1082 (SurvivorMale_Chest_Hoodie_Down_Tintable.adr). What the client
        // actually loaded for a male character was row 1597 -
        // SurvivorFemale_Chest_Hoodie_Up_Tintable.adr (gm-clicksession.log L11951, x46). So a
        // GENDER_ID of 0 does not mean "skip me", it WINS: it is a wildcard row and the first
        // wildcard beats every gendered one. That is why zeroed GENDER_IDs are not a cosmetic
        // data blemish but the whole defect, and why the census models them this way.
        uint[] ordered = [
            .. group.Where(id =>
                ZoneDynamicAppearance.RowsById.TryGetValue(id, out var wildcard)
                    && wildcard.Gender == 0),
            .. group.Where(id =>
                !ZoneDynamicAppearance.RowsById.TryGetValue(id, out var wildcard)
                    || wildcard.Gender != 0),
        ];

        foreach (uint rowId in ordered)
        {
            if (!ZoneDynamicAppearance.RowsById.TryGetValue(
                rowId, out ZoneDynamicAppearance.AppearanceRow row))
            {
                continue;
            }

            if (row.Gender != gender && row.Gender != 0)
            {
                continue;
            }

            ZoneDynamicAppearance.GroupTints.TryGetValue(
                row.Group, out (string DecalTint, string TilingTint) tint);

            string problem = string.Empty;

            uint bakedGender = GenderModels.BakedGenderOf(row.Mesh);
            if (bakedGender != 0 && bakedGender != gender)
            {
                problem =
                    $"the row the client picks names \"{row.Mesh}\", which is the "
                        + $"{GenderModels.NameOf(bakedGender)} body's mesh — it will NOT cover a "
                        + $"{GenderModels.NameOf(gender)} character";
            }
            else if (tintable && IsUntinted(tint.DecalTint) && IsUntinted(tint.TilingTint))
            {
                problem =
                    $"shader group {row.Group} carries DecalTint=\"{tint.DecalTint}\" "
                        + $"TilingTint=\"{tint.TilingTint}\" — both untinted, so a tintable mesh "
                        + "renders GREY";
            }

            return new Verdict(
                itemDefinitionId, gender, wire, rowId, row.Mesh, row.Group,
                tint.DecalTint, tint.TilingTint, problem);
        }

        return new Verdict(
            itemDefinitionId, gender, wire, 0, string.Empty, 0, string.Empty, string.Empty,
            $"the item has {group.Length} appearance row(s) and NOT ONE of them applies to a "
                + $"{GenderModels.NameOf(gender)} body — the client applies no shader group at all "
                + "and the mesh composites untinted");
    }

    /// <summary>
    /// Walk every wardrobe-grantable apparel id, every weapon-skin id and every wearable the ground
    /// tables can drop, on BOTH bodies, and print what will be wrong before anyone has to click it.
    /// </summary>
    internal static (int Checked, List<Verdict> Problems) Run(bool verbose = true)
    {
        var problems = new List<Verdict>();
        int considered = 0;

        var ids = new SortedSet<uint>(ZoneWardrobe.GrantItemIds);
        foreach (uint id in ZoneWardrobe.WeaponGrantItemIds)
        {
            ids.Add(id);
        }

        foreach (uint id in ZoneCharacterEquipment.GroundWearableIds())
        {
            ids.Add(id);
        }

        foreach (uint itemId in ids)
        {
            string mesh = ZoneWardrobe.MeshOf(itemId, "grey census", log: false);
            if (mesh.Length == 0)
            {
                continue;
            }

            foreach (uint gender in (uint[])[GenderModels.Male, GenderModels.Female])
            {
                considered++;
                Verdict verdict = Resolve(
                    itemId, gender, GenderModels.Resolve(mesh, gender, itemId));
                if (verdict.Problem.Length > 0)
                {
                    problems.Add(verdict);
                }
            }
        }

        if (!verbose)
        {
            return (considered, problems);
        }

        Console.WriteLine(
            $"[SKIN] GREY CENSUS: {considered:N0} (item, body) pair(s) resolved through the "
                + "transmitted appearance table exactly as the client resolves them — "
                + $"{problems.Count:N0} will not render correctly.");

        if (problems.Count == 0)
        {
            Console.WriteLine(
                "[SKIN] GREY CENSUS: every grantable skin picks a row of its own body's gender and "
                    + "a shader group with a real DecalTint/TilingTint. Nothing in the catalogue "
                    + "is predicted grey.");
            return (considered, problems);
        }

        foreach (Verdict verdict in problems.Take(40))
        {
            Console.WriteLine(
                $"[SKIN] GREY CENSUS ⚠ item {verdict.Item} ({GameData.NameOf(verdict.Item)}) on a "
                    + $"{GenderModels.NameOf(verdict.Gender)} body: we send "
                    + $"\"{verdict.MeshWeSend}\", row {verdict.Row} group {verdict.Group} — "
                    + verdict.Problem);
        }

        if (problems.Count > 40)
        {
            Console.WriteLine(
                $"[SKIN] GREY CENSUS: {problems.Count - 40:N0} more, same shapes — "
                    + string.Join(",", problems.Skip(40).Select(v => v.Item).Distinct().Take(60)));
        }

        return (considered, problems);
    }
}
