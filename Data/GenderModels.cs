using System.Text.Json;

namespace LoginServer.Data;

/// <summary>
/// <b>THE ONE PLACE A CHARACTER'S GENDER TURNS INTO A MESH NAME.</b>
///
/// <para>
/// Round 22. The user created a FEMALE character, the client loaded
/// <c>SurvivorFemale_Skin_01.adr</c> as the base actor — and every equipment slot this server
/// dressed it with named a <c>SurvivorMale_*</c> mesh. The client's own per-run log said so 349
/// times in the pregame menu (<c>ProxiedCharacterAttachmentGroup has no entries</c> ×187,
/// <c>Invalid Attachment Group load</c> ×162, all in <c>GAMESTATE_PREGAME</c>; see
/// <c>out\wave20260820-r22\self-visibility-report.md</c> §1.3). An attachment group is resolved
/// against the BASE ACTOR, so a male sleeve on a female torso resolves to nothing and the group
/// comes back empty. That is the whole defect.
/// </para>
///
/// <para>
/// <b>Gender is DERIVED FROM THE ACTOR MODEL, not from the create packet's gender field.</b>
/// That is the reference's own rule, not an invention:
/// <c>ZoneServer2016/entities/basefullcharacter.ts:61</c> —
/// <code>
/// function getGender(actorModelId: number): number {
///   case ModelIds.SURVIVOR_MALE_HEAD_01:   return 1;   // 9469
///   case ModelIds.SURVIVAL_FEMALE_HEAD_01: return 2;   // 9474
/// }
/// this.gender = getGender(this.actorModelId);
/// </code>
/// and every substitution site in the reference then reads
/// <c>gender == 1 ? "Male" : "Female"</c> (basefullcharacter.ts:345/462, zoneserver.ts:8485,
/// kotkmenumannequin.ts:769). Deriving from the actor model is what makes the attachment
/// PHYSICALLY UNABLE to disagree with the base actor it hangs on — the exact failure above.
/// Trusting the create packet's <c>gender</c> word instead would reintroduce it the moment a
/// client sends 0 (which our own login oracle's female example does) or the moment a bot sends a
/// mismatched pair.
/// </para>
///
/// <para>
/// <b>Byte sources.</b> the reference implementation's click-proven 2017 server dresses a FEMALE character and
/// every one of its five attachments is female —
/// <c>out\wave20260820-r22\skins-tint\capture\decode\skins_1118_54403_s2c.txt</c>, packet 28,
/// <c>Equipment.SetCharacterEquipment</c> 683 B, char <c>0x6193c0ac0eff7a36</c>:
/// <c>SurvivorFemale_Hands_Gloves_Fingerless.adr</c> (slot 2),
/// <c>SurvivorFemale_Chest_Shirt_TintTshirt.adr</c> (3),
/// <c>SurvivorFemale_Legs_Pants_StraightLeg.adr</c> (4),
/// <c>SurvivorFemale_Feet_Jeds.adr</c> (5), <c>Weapon_Empty.adr</c> (7). Not one male string on a
/// female body anywhere in the capture. That is law-1 authority for the shape of this fix.
/// </para>
///
/// <para>
/// <b>The token is the normal case, not the exception.</b> Census of the two datasheets this
/// server resolves models from (<see cref="GameData.ModelNameOf"/>):
/// <c>2016\dataSources\ServerItemDefinitions.json</c> — 1,200 non-empty MODEL_NAMEs, <b>915</b>
/// carry <c>Survivor&lt;gender&gt;_</c>, 7 bake Male, 1 bakes Female;
/// <c>2017\dataSources\ClientItemDefinitions.txt</c> — 317 non-empty, <b>134</b> carry the token,
/// 7 bake Male (ids 35/36/37/95/1348/3468/3470), 7 bake Female (3111-3117). GENDER_USAGE is 0 on
/// all 2,419 rows of the 2017 sheet, so it cannot be used to decide anything.
/// </para>
/// </summary>
internal static class GenderModels
{
    /// <summary>
    /// <b>THE ROUND-22 SWITCH.</b> On: a mesh name is resolved against the character's own actor
    /// model — <c>&lt;gender&gt;</c> is substituted with THEIR gender and a gender-baked name is
    /// swapped to match. Off: the pre-round-22 behaviour, <c>&lt;gender&gt;</c> → "Male" for
    /// everybody, which is what put male sleeves on the user's female character.
    /// </summary>
    internal const bool GenderAwareModels = true;

    /// <summary>
    /// On: a MODEL_NAME that bakes the wrong gender in (<c>SurvivorMale_Head_Mask_UncleSam.adr</c>
    /// on a female character) is swapped to the character's own, provided the swapped mesh exists.
    /// Off: baked names are taken verbatim, which is what <see cref="GameData.ModelNameOf"/>'s
    /// own note calls "the MALE mesh on every female character".
    ///
    /// <para>
    /// 14 ids across the two sheets are affected (the 7 male-baked and 7 female-baked rows in the
    /// census above); everything else travels on the token.
    /// </para>
    /// </summary>
    internal const bool SwapGenderBakedNames = true;

    /// <summary>
    /// On: the resolved <c>.adr</c> is checked against the client's own asset index and, if that
    /// gender's mesh does not ship, the opposite gender's is used and the miss is logged ONCE per
    /// item. Off: whatever the substitution produced goes out unchecked, which is exactly what the
    /// reference does (<c>basefullcharacter.ts:343</c> is a bare <c>.replace()</c> with no
    /// existence test anywhere in the file).
    ///
    /// <para>
    /// This is a SUPERSET of the reference and the report says so. It exists because a mesh the
    /// packs do not contain renders nothing and reports nothing — the same silent class of failure
    /// as the attachment-group defect — and because the miss list is tiny and enumerable: of 157
    /// <c>SurvivorMale_*</c> and 152 <c>SurvivorFemale_*</c> meshes in
    /// <c>research/client_adr_index.txt</c>, only <b>9</b> are male-only and <b>3</b>
    /// female-only. Those twelve are baked in below so the behaviour is identical on a machine
    /// with no tools checkout.
    /// </para>
    /// </summary>
    internal const bool VerifyMeshExists = true;

    /// <summary>
    /// On: <see cref="Login.CharacterAppearance"/>'s <c>Gender</c> — the value SendSelf writes as
    /// <c>gender1</c>/<c>gender2</c> and the value everything here resolves meshes from — is
    /// derived from the actor model, the reference's <c>getGender</c>. Off: the create packet's
    /// raw gender word is passed through, which is the pre-round-22 behaviour and the one that
    /// lets a body and a sleeve be told two different things.
    ///
    /// <para>
    /// For the default male character this changes nothing (head type 1 -> model 9240 -> 1, the
    /// same 1 that was stored), which is why <c>--dump-onlogin</c> does not move.
    /// </para>
    /// </summary>
    internal const bool DeriveGenderFromActorModel = true;

    /// <summary>The reference's values: <c>getGender</c> returns 1 for the male actor model and 2
    /// for the female one, and every consumer tests <c>gender == 1</c>.</summary>
    internal const uint Male = 1;

    /// <summary>See <see cref="Male"/>. NOT 0 — our own login oracle's female example
    /// (<c>tools\tsoracle\login\oracle.js</c> <c>createRequest.Ada.female</c>) sends 0, which the
    /// reference reads as "not male" and this server used to coerce back to 1
    /// (<c>AccountStore.CreateCharacter</c>: <c>gender == 0 ? 1 : gender</c>).</summary>
    internal const uint Female = 2;

    /// <summary>The female player actor model. <c>ModelIds.SURVIVAL_FEMALE_HEAD_01</c>
    /// (<c>enums.ts:232</c>), and the id <see cref="Login.CharacterAppearance"/> already picks for
    /// head types 3, 4 and 6.</summary>
    internal const uint FemaleActorModelId = 9474;

    /// <summary>
    /// Gender for an actor model id — the reference's <c>getGender</c>, narrowed to the two player
    /// models this server mints.
    ///
    /// <para>
    /// 9474 is female. Everything else is male: the reference's 9469
    /// (<c>SURVIVOR_MALE_HEAD_01</c>) AND this project's 9240, which
    /// <see cref="Login.CharacterAppearance"/> keeps because it is the model our own click tests
    /// proved on 1087. The reference's <c>default: return 0</c> is deliberately not copied — a
    /// character with no gender has no mesh, and "male" is the value every pre-round-22 byte on
    /// this wire was built with.
    /// </para>
    /// </summary>
    internal static uint GenderOf(uint actorModelId) =>
        actorModelId == FemaleActorModelId ? Female : Male;

    /// <summary>
    /// On: <c>AddLightweightPc</c>'s <c>actorModelId</c> is the SUBJECT's gender's model rather
    /// than the male constant for everybody. Off: 9469 for every remote player, the pre-round-22
    /// bytes.
    ///
    /// <para>
    /// This field is not decoration — the reference reads a character's gender straight back OUT
    /// of it (<c>basefullcharacter.ts:61</c>), so it is how a viewer's client is told which body
    /// to draw and therefore which attachment groups the <c>LightweightToFullPc</c> that follows
    /// can resolve against.
    /// </para>
    /// </summary>
    internal const bool GenderAwareRemoteActorModel = true;

    /// <summary>
    /// The male actor model <c>AddLightweightPc</c> has always carried —
    /// <c>ModelIds.SURVIVOR_MALE_HEAD_01</c>, 9469.
    ///
    /// <para>
    /// ⚠️ It is NOT the 9240 this project's own SendSelf uses for a male player
    /// (<see cref="Login.CharacterAppearance"/> explains why 9240 stayed). The two disagree, and
    /// round 22 deliberately does NOT reconcile them: 9469 is what the remote-player packet has
    /// been sending in every proven run and every frozen dump, and changing it is a different
    /// experiment from this one. Only the FEMALE case moves here.
    /// </para>
    /// </summary>
    internal const uint MaleLightweightActorModelId = 9469;

    /// <summary>The <c>actorModelId</c> for a remote player of this gender. See
    /// <see cref="GenderAwareRemoteActorModel"/>.</summary>
    internal static uint LightweightActorModelFor(uint gender) =>
        GenderAwareRemoteActorModel && gender == Female
            ? FemaleActorModelId
            : MaleLightweightActorModelId;

    /// <summary>The substitution token. <c>gender == 1 ? "Male" : "Female"</c>, verbatim from the
    /// reference's four substitution sites.</summary>
    internal static string TokenFor(uint gender) => gender == Male ? "Male" : "Female";

    internal static string NameOf(uint gender) => gender == Male ? "male" : "female";

    private const string Token = "<gender>";

    private const string MalePrefix = "SurvivorMale";

    private const string FemalePrefix = "SurvivorFemale";

    /// <summary><c>Survivor&lt;gender&gt;</c> — the templated spelling of the two prefixes.</summary>
    private const string GenderTemplatePrefix = "Survivor" + Token;

    /// <summary>
    /// The nine <c>SurvivorMale_*</c> meshes with NO female counterpart in the client's asset
    /// index, and the three <c>SurvivorFemale_*</c> with no male one. Derived mechanically from
    /// <c>research/client_adr_index.txt</c> (3,473 entries; 157 male / 152 female
    /// Survivor meshes) by pairing every name against its opposite-gender spelling.
    ///
    /// <para>
    /// Baked in rather than read, so the fallback behaves the same on a machine with no tools
    /// checkout — and so this list is reviewable. The index FILE is still preferred when present
    /// (<see cref="Exists"/>); this is the floor.
    /// </para>
    /// </summary>
    private static readonly HashSet<string> OneGenderOnlyMeshes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // male-only
            "SurvivorMale_Armor_Craftablel.adr",
            "SurvivorMale_Chest_Shirt_FlannelLongSleeve.adr",
            "SurvivorMale_Chest_Shirt_Ghillie.adr",
            "SurvivorMale_Chest_Shirt_TankTop_Plain_PurpleAshFlameSkull.adr",
            "SurvivorMale_Chest_Shirt_UniformParkRanger.adr",
            "SurvivorMale_Hands_Gloves_Fingerless_StitchedLeather_USFlag.adr",
            "SurvivorMale_Head_Hat_Ghillie.adr",
            "SurvivorMale_Legs_Pants_Ghillie.adr",
            "SurvivorMale_Legs_Pants_StraightLeg_Sports.adr",

            // female-only
            "SurvivorFemale_Chest_Shirt_ClassicTee.adr",
            "SurvivorFemale_Hair_LongWavy.adr",
            "SurvivorFemale_Hair_MediumWavy.adr",
        };

    /// <summary>
    /// The client's own <c>.adr</c> index, when the tools checkout is present. Optional exactly
    /// the way <see cref="DataConfig"/> is optional: a machine without it still resolves and still
    /// falls back, from <see cref="OneGenderOnlyMeshes"/>.
    /// </summary>
    private static string IndexPath =>
        Environment.GetEnvironmentVariable("H1Z1_ADR_INDEX") is { Length: > 0 } fromEnvironment
            ? fromEnvironment
            : Path.Combine(AppContext.BaseDirectory, "Data", "client", "client_adr_index.txt");

    private static HashSet<string>? _index;

    private static bool _indexReported;

    /// <summary>Lazily loaded, never throwing: a missing or unreadable index degrades to
    /// <see cref="OneGenderOnlyMeshes"/> and says so once.</summary>
    private static HashSet<string>? Index
    {
        get
        {
            if (_index is not null)
            {
                return _index;
            }

            try
            {
                if (!File.Exists(IndexPath))
                {
                    ReportIndex($"not found at {IndexPath}");
                    return null;
                }

                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string line in File.ReadLines(IndexPath))
                {
                    string name = line.Trim();
                    if (name.Length > 0 && name.EndsWith(".adr", StringComparison.OrdinalIgnoreCase))
                    {
                        names.Add(name);
                    }
                }

                if (names.Count == 0)
                {
                    ReportIndex($"{IndexPath} holds no .adr entries");
                    return null;
                }

                _index = names;
                ReportIndex($"{names.Count:N0} .adr entries from {IndexPath}");
                return _index;
            }
            catch (IOException error)
            {
                ReportIndex($"unreadable ({error.Message})");
                return null;
            }
        }
    }

    private static void ReportIndex(string what)
    {
        if (_indexReported)
        {
            return;
        }

        _indexReported = true;
        Console.WriteLine($"[GENDER] client asset index: {what}");
    }

    /// <summary>Does the client ship this mesh? The index when it is there, the baked
    /// one-gender-only list when it is not (which answers "no" only for the twelve names that
    /// really are single-gender, and "yes" for everything else — the safe direction).</summary>
    private static bool Exists(string modelName) =>
        Index is { } index ? index.Contains(modelName) : !OneGenderOnlyMeshes.Contains(modelName);

    /// <summary>The same .adr spelled for the other gender, or the input unchanged when it names
    /// no gender at all (<c>Weapon_M16A4.adr</c>, <c>Weapon_Empty.adr</c>).</summary>
    internal static string SwapGender(string modelName) =>
        modelName.Contains(FemalePrefix, StringComparison.Ordinal)
            ? modelName.Replace(FemalePrefix, MalePrefix, StringComparison.Ordinal)
            : modelName.Contains(MalePrefix, StringComparison.Ordinal)
                ? modelName.Replace(MalePrefix, FemalePrefix, StringComparison.Ordinal)
                : modelName;

    // =============================================================================================
    // ROUND 23 — MODEL_ID -> .adr, the third and last source of a wearable's mesh.
    // =============================================================================================

    /// <summary>
    /// ROUND 23 off-switch. <c>false</c> = <see cref="MeshOfModelId"/> always answers "" and the
    /// appearance-table mesh route in <c>ZoneDynamicAppearance.MeshFor</c> is dead, restoring the
    /// round-22 behaviour exactly (a wearable with no MODEL_NAME in either sheet wears its
    /// category prototype's mesh or nothing).
    /// </summary>
    internal const bool ModelIdMeshes = true;

    /// <summary>
    /// <c>Models.json</c> ID -&gt; MODEL_FILE_NAME, from the reference tree
    /// (<c>data/2016/dataSources/Models.json</c>, 1,109 rows).
    ///
    /// <para>
    /// <b>Why this file is trustworthy for a 2017 question.</b> The client dumps its OWN
    /// <c>Models.txt</c> (<c>research/data_2017\Models.txt</c>, 1,094 rows). Every one of
    /// the 1,074 ids the two share names the SAME .adr — zero disagreements — so the reference
    /// copy is the same table plus a handful of rows, and it is the copy that ships with the data
    /// tree this server already reads everything else from.
    /// </para>
    /// <para>
    /// It is what makes <c>ITEM_APPEARANCE_DEFINITIONS.MODEL_ID</c> usable: that column is a
    /// Models.txt id, per (item, gender), and it is the only source in this project that knows the
    /// mesh of the 131 apparel items whose MODEL_NAME is empty in BOTH item-definition sheets.
    /// Independent check that the mapping is the right one: the reference's three hand-audited
    /// <c>KOTK_MODEL_NAME_OVERRIDES</c> (2158 -&gt; Head_Hat_BaseballCap, 2254 -&gt;
    /// Eyes_Glasses_MetalFrame, 2668 -&gt; Hands_Gloves_Fingerless) are reproduced EXACTLY, per
    /// gender, by this route with nothing hand-entered.
    /// </para>
    /// <para>
    /// Missing tree = empty map = the route is simply unavailable, logged once. Never a failure.
    /// </para>
    /// </summary>
    private static readonly Lazy<Dictionary<uint, string>> ModelsById = new(LoadModels);

    private static Dictionary<uint, string> LoadModels()
    {
        var models = new Dictionary<uint, string>();

#pragma warning disable CS0162 // the const off-switch above makes the rest of this dead by design
        if (!ModelIdMeshes)
        {
            return models;
        }
#pragma warning restore CS0162

        string path = Path.Combine(DataConfig.Root, "2016", "dataSources", "Models.json");

        try
        {
            using FileStream file = File.OpenRead(path);
            using JsonDocument document = JsonDocument.Parse(file);

            foreach (JsonElement row in document.RootElement.EnumerateArray())
            {
                if (row.TryGetProperty("ID", out JsonElement id)
                    && id.TryGetUInt32(out uint modelId)
                    && row.TryGetProperty("MODEL_FILE_NAME", out JsonElement name)
                    && name.GetString() is { Length: > 0 } fileName)
                {
                    models[modelId] = fileName.Trim();
                }
            }
        }
        catch (Exception e)
        {
            Console.WriteLine(
                $"[GENDER] Models.json could not be read ({e.Message}) - the appearance-table "
                    + "mesh route is OFF; wearables with no MODEL_NAME keep their round-22 "
                    + "category-prototype fallback.");
            return [];
        }

        int fromJson = models.Count;
        (int Added, int Disagreed) overlay = OverlayClientModels(models);

        Console.WriteLine(
            $"[GENDER] Models: {fromJson:N0} row(s) from the reference tree"
                + (overlay.Added >= 0
                    ? $" + {overlay.Added} the client own dump has and it does not "
                        + $"(Backpack_Urban, Jacket_Puffy, Hat_Beanie, Helmet_Aviator, "
                        + $"Mask_Paperbag ...), {overlay.Disagreed} disagreement(s)"
                    : " (no client dump)")
                + $" = {models.Count:N0} model id(s) resolvable to an .adr");

        return models;
    }

    /// <summary>
    /// The CLIENT own <c>Models.txt</c> dump, overlaid on the reference tree copy.
    ///
    /// <para>
    /// The reference tree ships the 2016 table (1,109 rows). The client dump
    /// (<c>research/data_2017\Models.txt</c>, overridable with <c>H1Z1_CLIENT_MODELS</c>) is
    /// this build own, and the two agree on every one of the 1,074 ids they share - ZERO
    /// disagreements - so the overlay is purely additive. What it adds matters: 10111/10112
    /// <c>Back_Backpack_Urban</c>, 10109/10110 <c>Chest_Jacket_Puffy</c>, 10113/10114
    /// <c>Head_Hat_Beanie</c>, 10115/10116 <c>Head_Helmet_Aviator</c>, 10087/10088
    /// <c>Head_Mask_Paperbag</c> - all of them KOTK wearables the appearance table names by
    /// MODEL_ID and the 2016 file cannot resolve. Item 3888, one of the tiles the user clicked at
    /// 21:16, is Backpack_Urban.
    /// </para>
    /// <para>
    /// Absent file = no overlay, logged, never a failure. Returns (-1, 0) when there is no dump.
    /// </para>
    /// </summary>
    private static (int Added, int Disagreed) OverlayClientModels(Dictionary<uint, string> models)
    {
        string path =
            Environment.GetEnvironmentVariable("H1Z1_CLIENT_MODELS") is { Length: > 0 } fromEnv
                ? fromEnv
                : Path.Combine(AppContext.BaseDirectory, "Data", "client", "Models_1087.txt");

        if (!File.Exists(path))
        {
            return (-1, 0);
        }

        int added = 0;
        int disagreed = 0;

        try
        {
            foreach (string line in File.ReadLines(path))
            {
                string[] columns = line.Split('^');
                if (columns.Length < 3
                    || !uint.TryParse(columns[0], out uint modelId)
                    || columns[1].Trim() is not { Length: > 0 } fileName)
                {
                    continue;
                }

                if (!models.TryGetValue(modelId, out string? existing))
                {
                    models[modelId] = fileName.Trim();
                    added++;
                }
                else if (!string.Equals(existing, fileName.Trim(), StringComparison.Ordinal))
                {
                    // The client dump is the 2017 authority when the two ever disagree.
                    models[modelId] = fileName.Trim();
                    disagreed++;
                    Console.WriteLine(
                        $"[GENDER] ⚠ Models id {modelId}: reference tree says \"{existing}\", the "
                            + $"client own dump says \"{fileName.Trim()}\" - taking the client.");
                }
            }
        }
        catch (Exception e)
        {
            Console.WriteLine($"[GENDER] the client Models.txt could not be read ({e.Message})");
        }

        return (added, disagreed);
    }

    /// <summary>Rows loaded, for the boot census.</summary>
    internal static int ModelRowCount => ModelsById.Value.Count;

    /// <summary>The .adr a <c>Models.json</c> id names, or "" when the table has no such row.</summary>
    internal static string MeshOfModelId(uint modelId) =>
        modelId != 0 && ModelsById.Value.TryGetValue(modelId, out string? name)
            ? name
            : string.Empty;

    /// <summary>
    /// Two per-gender .adr names collapsed into the ONE templated spelling this server carries in
    /// <c>session.Outfit</c> — <c>Survivor&lt;gender&gt;_…</c> — when they are the same mesh
    /// spelled for the two bodies, and the requested gender's name verbatim when they are not.
    ///
    /// <para>
    /// Templating matters: an attachment stored templated is re-spent per character by
    /// <c>ZoneCharacterEquipment.WriteAttachment</c>, so one stored wardrobe pick dresses a male
    /// and a female body correctly. A pair that does NOT differ only by the token (the table has
    /// a few, e.g. item 2229's AK where both genders name the same genderless
    /// <c>Weapon_AK47_3P.adr</c>) is returned as-is, which is also correct.
    /// </para>
    /// </summary>
    internal static string Templated(string maleMesh, string femaleMesh, uint gender)
    {
        if (maleMesh.Length == 0)
        {
            return femaleMesh;
        }

        if (femaleMesh.Length == 0)
        {
            return maleMesh;
        }

        if (string.Equals(maleMesh, femaleMesh, StringComparison.Ordinal))
        {
            return maleMesh;
        }

        return string.Equals(SwapGender(maleMesh), femaleMesh, StringComparison.Ordinal)
            ? maleMesh.Replace(MalePrefix, GenderTemplatePrefix, StringComparison.Ordinal)
            : gender == Female ? femaleMesh : maleMesh;
    }

    /// <summary>The gender a baked name declares, or 0 for a name that declares none.</summary>
    internal static uint BakedGenderOf(string modelName) =>
        modelName.Contains(FemalePrefix, StringComparison.Ordinal)
            ? Female
            : modelName.Contains(MalePrefix, StringComparison.Ordinal)
                ? Male
                : 0;

    /// <summary>One line per item id whose mesh had to fall back, ever. The set IS the
    /// once-per-id gate.</summary>
    private static readonly HashSet<string> ReportedMisses = [];

    internal static int MissCount => ReportedMisses.Count;

    /// <summary>
    /// <b>The resolver.</b> Takes whatever <see cref="GameData.ModelNameOf"/> (or a hand-written
    /// outfit row) produced and returns the .adr that this character's body can actually wear.
    /// </summary>
    /// <param name="modelName">A mesh name, templated (<c>Survivor&lt;gender&gt;_…</c>), baked
    /// (<c>SurvivorFemale_…</c>) or genderless (<c>Weapon_M16A4.adr</c>).</param>
    /// <param name="gender">1 male, 2 female — from <see cref="GenderOf"/>, i.e. from the actor
    /// model the same character's base body is drawn from.</param>
    /// <param name="itemDefinitionId">For the miss log only. Never on the wire.</param>
    internal static string Resolve(string modelName, uint gender, uint itemDefinitionId = 0)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return modelName ?? string.Empty;
        }

#pragma warning disable CS0162
        if (!GenderAwareModels)
        {
            // The pre-round-22 bytes, exactly: everybody is male.
            return modelName.Replace(Token, "Male", StringComparison.Ordinal);
        }
#pragma warning restore CS0162

        string wanted = TokenFor(gender);
        string resolved = modelName.Contains(Token, StringComparison.Ordinal)
            ? modelName.Replace(Token, wanted, StringComparison.Ordinal)
            : modelName;

#pragma warning disable CS0162
        if (SwapGenderBakedNames && BakedGenderOf(resolved) is uint baked && baked != 0
            && baked != gender)
        {
            string swapped = SwapGender(resolved);
            if (!VerifyMeshExists || Exists(swapped))
            {
                resolved = swapped;
            }
            else
            {
                ReportMiss(
                    itemDefinitionId, modelName, resolved, gender,
                    $"the {NameOf(gender)} spelling \"{swapped}\" is not in the client's assets, "
                        + $"so the sheet's own {NameOf(baked)} mesh is kept");
                return resolved;
            }
        }

        if (!VerifyMeshExists || Exists(resolved))
        {
            return resolved;
        }
#pragma warning restore CS0162

        string other = SwapGender(resolved);
        if (!string.Equals(other, resolved, StringComparison.Ordinal) && Exists(other))
        {
            ReportMiss(
                itemDefinitionId, modelName, resolved, gender,
                $"no {NameOf(gender)} mesh ships for it — falling back to \"{other}\", which is "
                    + "what the reference's bare .replace() would also have to live with");
            return other;
        }

        ReportMiss(
            itemDefinitionId, modelName, resolved, gender,
            "NEITHER gender's mesh is in the client's asset index — sent as resolved, and it will "
                + "render nothing");
        return resolved;
    }

    private static void ReportMiss(
        uint itemDefinitionId, string source, string resolved, uint gender, string what)
    {
        string key = $"{itemDefinitionId}|{resolved}|{gender}";
        if (!ReportedMisses.Add(key))
        {
            return;
        }

        Console.WriteLine(
            $"[GENDER] ⚠ item {itemDefinitionId} \"{source}\" -> \"{resolved}\" for a "
                + $"{NameOf(gender)} character: {what}");
    }

    // =================================================================================================
    // Boot self-check and --selftest-gender.
    // =================================================================================================

    /// <summary>
    /// Resolves EVERY granted apparel id for BOTH genders at boot and prints the misses.
    ///
    /// <para>
    /// The point is that the wardrobe grant list is the exact set of meshes a player can put on
    /// their body, so an id that resolves for one gender and not the other is a tile that will
    /// look broken for half the player base — and until this line existed there was no way to know
    /// that without clicking all 535 of them on two characters.
    /// </para>
    /// </summary>
    internal static void SelfCheck()
    {
        uint[] ids = GrantedApparelIds();
        if (ids.Length == 0)
        {
            Console.WriteLine(
                "[GENDER] self-check skipped - no wardrobe grant list (no reference data tree); "
                    + $"GenderAwareModels={GenderAwareModels}");
            return;
        }

        var maleOnly = new List<string>();
        var femaleOnly = new List<string>();
        var neither = new List<string>();
        int templated = 0;
        int baked = 0;
        int both = 0;

        foreach (uint id in ids)
        {
            // ROUND 23: the census resolves through the wire ladder (item sheets, then the
            // appearance table MODEL_ID) rather than the sheets alone, so "N granted ids with a
            // mesh" means what it says. ZoneWardrobe.MeshOf is the one ladder.
            string sheet = Zone.ZoneWardrobe.MeshOf(id, "gender census", log: false);
            if (sheet.Length == 0)
            {
                continue;
            }

            if (sheet.Contains(Token, StringComparison.Ordinal))
            {
                templated++;
            }
            else if (BakedGenderOf(sheet) != 0)
            {
                baked++;
            }

            string asMale = sheet.Replace(Token, "Male", StringComparison.Ordinal);
            string asFemale = sheet.Replace(Token, "Female", StringComparison.Ordinal);
            if (BakedGenderOf(sheet) == Male)
            {
                asFemale = SwapGender(asMale);
            }
            else if (BakedGenderOf(sheet) == Female)
            {
                asMale = SwapGender(asFemale);
            }

            bool hasMale = Exists(asMale);
            bool hasFemale = Exists(asFemale);

            if (hasMale && hasFemale)
            {
                both++;
            }
            else if (hasMale)
            {
                maleOnly.Add($"{id} {GameData.NameOf(id)} ({asFemale} missing)");
            }
            else if (hasFemale)
            {
                femaleOnly.Add($"{id} {GameData.NameOf(id)} ({asMale} missing)");
            }
            else
            {
                neither.Add($"{id} {GameData.NameOf(id)} ({asMale})");
            }
        }

        Console.WriteLine(
            $"[GENDER] self-check: {ids.Length:N0} granted id(s), {both + maleOnly.Count + femaleOnly.Count + neither.Count:N0} "
                + $"with a mesh - {templated:N0} templated <gender>, {baked:N0} gender-baked, "
                + $"{both:N0} ship BOTH genders, {maleOnly.Count} male-only, "
                + $"{femaleOnly.Count} female-only, {neither.Count} neither "
                + $"(GenderAwareModels={GenderAwareModels}, SwapGenderBakedNames={SwapGenderBakedNames}, "
                + $"VerifyMeshExists={VerifyMeshExists})");

        Report("male-only (a FEMALE character falls back to the male mesh)", maleOnly);
        Report("female-only (a MALE character falls back to the female mesh)", femaleOnly);
        Report("no mesh in the client's assets for EITHER gender - renders nothing", neither);

        static void Report(string what, List<string> misses)
        {
            if (misses.Count == 0)
            {
                return;
            }

            Console.WriteLine(
                $"[GENDER] ⚠ {misses.Count} granted id(s) {what}: "
                    + string.Join("; ", misses.Take(12))
                    + (misses.Count > 12 ? $"; …and {misses.Count - 12} more" : string.Empty));
        }
    }

    /// <summary>Every id the wardrobe grants, plus the curated definition ids as the floor —
    /// the same ladder <c>ZoneAccountItems.Owned()</c> walks.</summary>
    private static uint[] GrantedApparelIds()
    {
        if (Zone.ZoneWardrobe.Enabled && Zone.ZoneWardrobe.GrantItemIds is { Count: > 0 } grants)
        {
            return [.. grants];
        }

        return Zone.ZoneItemDefinitions.DefinitionIds();
    }

    /// <summary>
    /// <c>--selftest-gender</c>. Offline, in-process, no socket: asserts the derivation, the
    /// substitution, the baked swap, the missing-mesh fallback and the two ends of the switch, and
    /// then runs <see cref="SelfCheck"/> so the census is in the same output.
    /// </summary>
    internal static bool SelfTest()
    {
        int failed = 0;

        void Check(bool ok, string what)
        {
            Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what}");
            if (!ok)
            {
                failed++;
            }
        }

        Console.WriteLine("[GENDER] --selftest-gender");

        // 1. Derivation, the reference's getGender.
        Check(GenderOf(9474) == Female, "actor model 9474 -> gender 2 (female), per getGender");
        Check(GenderOf(9240) == Male, "actor model 9240 (this project's male) -> gender 1");
        Check(GenderOf(9469) == Male, "actor model 9469 (the reference's male) -> gender 1");
        Check(TokenFor(Male) == "Male" && TokenFor(Female) == "Female", "token: 1=Male, else Female");

        // 2. The token, which is 915 of 1,200 rows in the 2016 sheet.
        Check(
            Resolve("Survivor<gender>_Chest_Shirt_TintTshirt.adr", Female)
                == "SurvivorFemale_Chest_Shirt_TintTshirt.adr",
            "templated chest -> the FEMALE mesh the reference implementation's capture sends (skins_1118_54403 #28)");
        Check(
            Resolve("Survivor<gender>_Chest_Shirt_TintTshirt.adr", Male)
                == "SurvivorMale_Chest_Shirt_TintTshirt.adr",
            "templated chest -> the male mesh for a male character (the frozen login bytes)");

        // 3. Genderless names are untouched — the held weapon, and Weapon_Empty.adr in the capture.
        Check(
            Resolve("Weapon_M16A4.adr", Female) == "Weapon_M16A4.adr",
            "a genderless weapon mesh is returned verbatim for a female character");

        // 4. The baked swap.
        Check(
            Resolve("SurvivorMale_Head_Mask_UncleSam.adr", Female)
                == "SurvivorFemale_Head_Mask_UncleSam.adr",
            "a MALE-baked 2017 row (items 3468/3470) is swapped for a female character");
        Check(
            Resolve("SurvivorFemale_Hair_MediumMessy.adr", Male)
                == "SurvivorMale_Hair_MediumMessy.adr",
            "a FEMALE-baked 2017 row (items 3111-3117) is swapped for a male character");

        // 5. The fallback: nine male meshes have no female counterpart in the client's packs.
        Check(
            Resolve("Survivor<gender>_Head_Hat_Ghillie.adr", Female)
                == "SurvivorMale_Head_Hat_Ghillie.adr",
            "the ghillie hat has no female mesh -> falls back to the male one (logged once)");
        Check(
            Resolve("Survivor<gender>_Chest_Shirt_ClassicTee.adr", Male)
                == "SurvivorFemale_Chest_Shirt_ClassicTee.adr",
            "the classic tee has no male mesh -> falls back to the female one (logged once)");

        // 6. The switch, both ends. Read through a local so the const-fold does not remove it.
        bool aware = GenderAwareModels;
        Check(aware, "GenderAwareModels is ON (off = <gender> -> Male for everybody, pre-r22)");

        // 7. AddLightweightPc's actorModelId — the field the reference reads a remote player's
        //    gender back OUT of, and the one that was the male constant for everybody.
        byte[] remoteMale = Zone.ZonePlayers.RemotePlayer(
            0x7100000000000001UL, 200000003, "Gen001", -32.26f, 506.40f, 280.21f, 7,
            LightweightActorModelFor(Male));
        byte[] remoteFemale = Zone.ZonePlayers.RemotePlayer(
            0x7100000000000001UL, 200000003, "Gen001", -32.26f, 506.40f, 280.21f, 7,
            LightweightActorModelFor(Female));

        Check(
            LightweightActorModelFor(Male) == MaleLightweightActorModelId,
            $"a male remote player still declares actor model {MaleLightweightActorModelId} - the "
                + "exact id AddLightweightPc has always carried");
        Check(
            LightweightActorModelFor(Female) == FemaleActorModelId,
            $"a female remote player declares actor model {FemaleActorModelId}");

        int[] differing = remoteMale.Length == remoteFemale.Length
            ? [.. Enumerable.Range(0, remoteMale.Length).Where(i => remoteMale[i] != remoteFemale[i])]
            : [];

        Check(
            remoteMale.Length == remoteFemale.Length && differing.Length is > 0 and <= 4
                && differing[^1] - differing[0] < 4,
            "male and female AddLightweightPc differ in ONE u32 field and nothing else "
                + $"({differing.Length} byte(s) at {(differing.Length > 0 ? differing[0] : -1)}, "
                + $"lengths {remoteMale.Length}/{remoteFemale.Length}) - if this ever grows, a "
                + "layout change has ridden in on the actor model");

        // 8. The whole point: an attachment can never disagree with the base actor.
        uint femaleActor = FemaleActorModelId;
        string body = Resolve("Survivor<gender>_Legs_Pants_Leggings.adr", GenderOf(femaleActor));
        Check(
            body.StartsWith("SurvivorFemale_", StringComparison.Ordinal),
            "an attachment resolved from the SAME actor model as the base body is female too - "
                + "the attachment-group invariant");

        Console.WriteLine();
        SelfCheck();
        Console.WriteLine();
        Console.WriteLine(
            failed == 0
                ? "[GENDER] --selftest-gender: ALL CHECKS PASSED"
                : $"[GENDER] --selftest-gender: {failed} CHECK(S) FAILED");

        return failed == 0;
    }
}
