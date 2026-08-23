using System.Text.Json;
using System.Text.Json.Nodes;

namespace LoginServer.Zone;

/// <summary>
/// ROUND 29 — never hand this client an effect id it has no definition for.
///
/// <para><b>WHAT THE PLAYER SEES:</b> nothing new. What STOPS is the client's own
/// <c>GameMessages</c> spam — 47 lines of
/// <c>Failed to QueueCompositeEffectAtLocation due to missing effect definition for Id #N!</c> in
/// the 09:34 session alone — and, with it, whatever half-initialised effect slot the client was
/// left holding each time a lookup failed.</para>
///
/// <para><b>The 2026-08-22 09:34 session, PROVEN from two logs read side by side.</b>
/// <c>client/Logs\H1Z1 PlayClient (Live).log</c> carries exactly four failing ids:
/// <c>#5836</c> ×29, <c>#5840</c> ×12, <c>#5904</c> ×6 and <c>#0</c> ×2. Every one of the 5836 /
/// 5840 / 5904 lines sits IMMEDIATELY beside a <c>Projectile::Process</c> line in the same
/// session's <c>Projectile.log</c> (client log lines 5536/5537, 5538/5539, 5540/5541 … are
/// consecutive), and the counts track the server's own shot counts for that session
/// (36 <c>fire plo (AR15)</c>, 11 <c>fire plo (SHOTGUN)</c>). The two <c>#0</c> lines are at
/// 09:37:32, one on each side of <c>Despawn() fade time for "Common_Parachute01.adr"</c> — the
/// parachute teardown.</para>
///
/// <para><b>Where they come from — the origin nobody had audited.</b> They are not
/// <c>PlayWorldCompositeEffect</c> ids: the whole session's wire carries ten <c>0f 43</c> packets
/// and their ids are 5140/5157/5149/5139, all item <c>PICKUP_EFFECT</c> values. They come out of
/// <c>ReferenceData.ProjectileDefinitions</c> (<c>0x17 0x05</c>), the 131-row table this server
/// ships verbatim from the reference (<c>Data\projectileDefinitions.json</c>). Its
/// <c>TRACER_EFFECT_ID</c> / <c>FP_TRACER_EFFECT_ID</c> columns name composite effects the client
/// looks up the instant a round is in flight:
/// <list type="bullet">
/// <item><c>5836</c> — <c>TRACER_EFFECT_ID</c> on 13 rows (rifles + the Molotov).</item>
/// <item><c>5840</c> — <c>TRACER_EFFECT_ID</c> on row 70040 (the shotgun).</item>
/// <item><c>5904</c> — <c>FP_TRACER_EFFECT_ID</c> on the same row 70040 — which is why 5840 and
/// 5904 always arrive in first-person/third-person PAIRS in the client log.</item>
/// </list>
/// In the LIVE (post-2017) client's own table,
/// <c>out\data_pack\ActorCompositeEffectDefinitions.xml</c>, those three ids are
/// <c>PFX_Trail_Projectile_Bullet_Rifles_01</c>, <c>PFX_Trail_Projectile_Bullet_Shotgun_01</c> and
/// <c>PFX_Trail_Projectile_Bullet_Shotgun_01_1stPerson</c> — bullet tracers, exactly what a
/// projectile asks for. That table is the WRONG BUILD (data_pack is the live pack; the 2017
/// extraction in <c>out\data_2017</c> has no <c>Actor*Definitions.xml</c> at all), so it proves
/// what the ids MEAN, not that this build has them. What proves this build lacks them is the
/// client saying so, 47 times.</para>
///
/// <para><b>Why a deny list and not an allow list.</b> There is no 2017 composite-effect table on
/// disk. An allow list built from the live pack would be a lie in both directions: it contains
/// 5836 (which this build demonstrably lacks) and it may omit ids this build has. So the gate is
/// the honest one — ids this client build has ITSELF reported missing, plus 0, which is the
/// table's "no effect" sentinel and never a legal id. Every new
/// <c>Failed to QueueCompositeEffectAtLocation</c> line in a future click-test log is one more row
/// for <see cref="MissingInThisBuild"/>; the boot line prints the list so the next reader knows
/// what was already known.</para>
/// </summary>
internal static class ZoneEffects
{
    /// <summary>
    /// <b>Default ON.</b> Validate every composite/world effect id this server can put in front of
    /// the client, and drop the ones this build has no definition for. OFF ships the reference's
    /// bytes unaltered, which is the bisect row and the byte-parity row.
    /// </summary>
    internal const bool ClientKnownEffectsOnly = true;

    /// <summary>
    /// Composite-effect ids this client build has reported it cannot resolve, each with the
    /// evidence line that put it here. 0 is not from a log line — it is the table's "no effect"
    /// sentinel, and an id of 0 reaching a queue call is always a bug at the origin.
    /// </summary>
    internal static readonly (uint Id, string Meaning, string Evidence)[] MissingInThisBuild =
    [
        (5836, "PFX_Trail_Projectile_Bullet_Rifles_01 (live-pack name)",
            "client log 2026-08-22 09:34 session: 29 x \"missing effect definition for Id #5836\""),
        (5840, "PFX_Trail_Projectile_Bullet_Shotgun_01 (live-pack name)",
            "client log 2026-08-22 09:34 session: 12 x \"...Id #5840\""),
        (5904, "PFX_Trail_Projectile_Bullet_Shotgun_01_1stPerson (live-pack name)",
            "client log 2026-08-22 09:34 session: 6 x \"...Id #5904\""),
        (0, "the table's no-effect sentinel — never a legal id",
            "client log 2026-08-22 09:34 session: 2 x \"...Id #0\", both at the parachute despawn"),
    ];

    private static readonly HashSet<uint> Missing =
        [.. MissingInThisBuild.Select(row => row.Id)];

    /// <summary>Runtime gate. Same value as <see cref="ClientKnownEffectsOnly"/>; a field rather
    /// than the const so flipping the switch does not turn every guarded branch into dead code the
    /// compiler warns about.</summary>
    private static readonly bool Enabled = ClientKnownEffectsOnly;

    /// <summary>Ids already reported suppressed, so the log says each one once.</summary>
    private static readonly HashSet<uint> Reported = [];

    /// <summary>Every suppression, by id, for the boot/self-test summary.</summary>
    private static readonly Dictionary<uint, int> Suppressed = [];

    /// <summary>Total suppressions this process. Read by the self-test.</summary>
    internal static int SuppressedCount => Suppressed.Values.Sum();

    /// <summary>
    /// May this effect id go to the client? Logs <c>[FX] suppressed effect N from
    /// &lt;origin&gt;</c> once per id and then stays quiet, so a firefight does not bury the log.
    /// </summary>
    internal static bool Allowed(uint effectId, string origin)
    {
        if (!Enabled || !Missing.Contains(effectId))
        {
            return true;
        }

        Suppressed[effectId] = Suppressed.TryGetValue(effectId, out int seen) ? seen + 1 : 1;

        if (Reported.Add(effectId))
        {
            (uint _, string meaning, string evidence) =
                MissingInThisBuild.First(row => row.Id == effectId);

            Console.WriteLine(
                $"[FX] suppressed effect {effectId} from {origin} — this client build has no "
                    + $"definition for it ({meaning}). {evidence}. Further suppressions of this id "
                    + "are silent.");
        }

        return false;
    }

    /// <summary>Reset for the self-test so one run cannot leak into the next assertion.</summary>
    internal static void ResetForTest()
    {
        Reported.Clear();
        Suppressed.Clear();
    }

    // -----------------------------------------------------------------------------------------
    // ReferenceData.ProjectileDefinitions — the origin that produced all 47 failures
    // -----------------------------------------------------------------------------------------

    /// <summary>The five composite-effect columns of a projectile row, in the schema's names.</summary>
    internal static readonly string[] ProjectileEffectColumns =
    [
        "PROJECTILE_EFFECT_ID",
        "LAND_EFFECT_ID",
        "INDIRECT_DAMAGE_EFFECT_ID",
        "TRACER_EFFECT_ID",
        "FP_TRACER_EFFECT_ID",
    ];

    /// <summary>What one sanitising pass over the projectile table did.</summary>
    internal readonly record struct ProjectilePatch(
        int Rows, int Fields, IReadOnlyList<(uint Id, string Column, int Rows)> ByEffect);

    /// <summary>
    /// Rewrite every <see cref="ProjectileEffectColumns"/> value the client cannot resolve to 0
    /// (the table's own "no effect" value — 96 of the 131 rows already carry 0 in these columns,
    /// so 0 is a value the client's own reader handles on this exact table every boot). Widths do
    /// not change: each is a u32, so the packed body stays byte-for-byte the same LENGTH and only
    /// the named fields differ.
    ///
    /// <para>Returns null when nothing needed patching, so the caller can keep the reference's
    /// exact bytes in that case.</para>
    /// </summary>
    internal static (JsonDocument Table, ProjectilePatch Patch)? SanitiseProjectileTable(
        byte[] tableJson)
    {
        if (!Enabled)
        {
            return null;
        }

        JsonNode? root = JsonNode.Parse(tableJson);
        JsonArray? rows = root?["PROJECTILE_DEFINITIONS"]?.AsArray();

        if (rows is null)
        {
            Console.WriteLine(
                "[FX] ⚠️ projectileDefinitions.json has no PROJECTILE_DEFINITIONS array — the "
                    + "effect-id audit could not run and the table goes out unaltered.");
            return null;
        }

        var byEffect = new Dictionary<(uint Id, string Column), int>();
        int patchedRows = 0;
        int patchedFields = 0;

        foreach (JsonNode? row in rows)
        {
            JsonNode? data = row?["DATA"];

            if (data is null)
            {
                continue;
            }

            bool touched = false;

            foreach (string column in ProjectileEffectColumns)
            {
                if (data[column] is not JsonValue value
                    || !value.TryGetValue(out uint id)
                    || id == 0
                    || !Missing.Contains(id))
                {
                    continue;
                }

                data[column] = 0;
                touched = true;
                patchedFields++;

                byEffect[(id, column)] =
                    byEffect.TryGetValue((id, column), out int seen) ? seen + 1 : 1;
            }

            if (touched)
            {
                patchedRows++;
            }
        }

        if (patchedFields == 0)
        {
            return null;
        }

        foreach (((uint id, string column), int count) in byEffect)
        {
            Allowed(id, $"ProjectileDefinitions.{column} ({count} row(s))");
        }

        var patch = new ProjectilePatch(
            patchedRows,
            patchedFields,
            [.. byEffect.Select(kv => (kv.Key.Id, kv.Key.Column, kv.Value))
                .OrderBy(t => t.Id).ThenBy(t => t.Column)]);

        return (JsonDocument.Parse(root!.ToJsonString()), patch);
    }

    /// <summary>The one boot line the next click-test log is read for.</summary>
    internal static void PrintBootLine()
    {
        string ids = string.Join(
            ", ",
            MissingInThisBuild.Select(
                row => row.Id == 0
                    ? "0 (the no-effect sentinel)"
                    : $"{row.Id} ({row.Meaning.Split(' ')[0]})"));

        Console.WriteLine(
            $"[FX] known-only={(ClientKnownEffectsOnly ? "ON" : "OFF")} "
                + $"suppressed ids: {ids} — {SuppressedCount} field(s)/packet(s) held back so far. "
                + "The list is what THIS client build has itself logged as missing; there is no "
                + "2017 composite-effect datasheet on disk to allow-list against.");
    }
}
