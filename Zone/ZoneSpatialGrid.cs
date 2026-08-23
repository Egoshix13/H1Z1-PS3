namespace LoginServer.Zone;

/// <summary>
/// A uniform-cell spatial hash over the XZ plane, and the live instance of it that
/// <see cref="ZoneVisibility"/> uses to find "who is near this player" without walking every
/// player in the zone.
///
/// <para>
/// <b>Why this exists.</b> Round 18's visibility scan was O(N) per inbound position update: every
/// one of the ~10-20 updates a second each client sends walked the WHOLE registry, so the scan
/// cost alone was O(N²) per second — 150 players × 15 updates × 150 comparisons ≈ 337,000 distance
/// tests a second before a single packet is built. That was named as a KNOWN GAP in the round-18
/// handoff with the fix already identified: the reference keeps a <c>_charSpatialMap</c> of
/// <b>300-unit</b> cells (<c>zoneserver.ts</c> ~515 and its users) and asks it for the cells that
/// overlap the interest radius instead of asking the world.
/// </para>
///
/// <para>
/// <b>The cell size is the reference's 300, deliberately.</b> The despawn radius is 372
/// (<see cref="ZoneVisibility.DespawnRadius"/>), so a query spans <c>ceil(744 / 300) + 1</c> = 4
/// cells on each axis at worst — 16 cells visited per query. That is only a win when players are
/// SPREAD; 150 players standing on top of each other all land in one cell and the grid degrades
/// to exactly the old scan, minus the sort. This is stated plainly because the bot load runs
/// cluster around one spawn point and therefore measure the degenerate case, not the good one.
/// </para>
///
/// <para>
/// <b>⚠️ POSITIONS ARE READ LIVE, ONLY THE BUCKET IS CACHED.</b> <see cref="Track"/> stores which
/// cell an item was last seen in; <see cref="Query"/> re-reads the item's real coordinates through
/// the position accessor before it measures. So a stale bucket can only ever cause an item to be
/// missed (it sat in a cell the query did not visit) — it can never cause a wrong distance. The
/// only way to get a stale bucket is to move an item without calling <see cref="Track"/>, which is
/// why <see cref="ZoneVisibility"/> re-tracks the mover on every update and resynchronises
/// wholesale whenever the registry's population changes.
/// </para>
///
/// <para>
/// <b>THREADING.</b> None, on purpose, exactly like <see cref="PlayerRegistry"/>: every caller is
/// on the zone <c>SoeServer</c>'s datagram path, which is serialised end to end by that server's
/// <c>_gate</c>. See PlayerRegistry's threading remarks — the same warning applies here word for
/// word.
/// </para>
/// </summary>
/// <typeparam name="T">
/// What is being indexed. <see cref="ZoneSession"/> live; <c>int</c> in the boot self-check, which
/// is the whole reason this is generic — the self-check has to build a grid over synthetic points
/// at a moment when no session exists.
/// </typeparam>
internal sealed class SpatialGrid<T>(float cellSize, Func<T, (float X, float Z)> position)
    where T : notnull
{
    private readonly Dictionary<long, List<T>> _cells = [];
    private readonly Dictionary<T, long> _cellOf = [];

    /// <summary>How many items are indexed.</summary>
    public int Count => _cellOf.Count;

    /// <summary>How many non-empty cells the index holds. A crowd metric: 1 means everybody is in
    /// one bucket and the grid is doing nothing for you.</summary>
    public int CellCount => _cells.Count;

    /// <summary>Cells walked by <see cref="Query"/> since boot — the numerator of "was the grid
    /// worth it".</summary>
    public long CellsVisited { get; private set; }

    /// <summary>Items whose distance <see cref="Query"/> actually measured. Compare against
    /// <c>Count × queries</c>: that ratio IS the speedup over the brute-force scan.</summary>
    public long CandidatesTested { get; private set; }

    /// <summary>Queries served.</summary>
    public long Queries { get; private set; }

    /// <summary>
    /// Puts <paramref name="item"/> in the cell its CURRENT position falls in, moving it out of
    /// whatever cell it was in before. Idempotent, and cheap when the item has not crossed a cell
    /// boundary — which is the overwhelmingly common case for a walking player, since a cell is
    /// 300 units across and a position update covers centimetres.
    /// </summary>
    public void Track(T item)
    {
        (float x, float z) = position(item);
        long key = KeyFor(x, z);

        if (_cellOf.TryGetValue(item, out long existing))
        {
            if (existing == key)
            {
                return;
            }

            RemoveFromCell(existing, item);
        }

        _cellOf[item] = key;

        if (!_cells.TryGetValue(key, out List<T>? bucket))
        {
            bucket = [];
            _cells[key] = bucket;
        }

        bucket.Add(item);
    }

    /// <summary>Drops an item out of the index. True if it was in it.</summary>
    public bool Remove(T item)
    {
        if (!_cellOf.Remove(item, out long key))
        {
            return false;
        }

        RemoveFromCell(key, item);
        return true;
    }

    /// <summary>Empties the index. Counters survive — they are lifetime totals.</summary>
    public void Clear()
    {
        _cells.Clear();
        _cellOf.Clear();
    }

    /// <summary>Whether an item is indexed at all.</summary>
    public bool Contains(T item) => _cellOf.ContainsKey(item);

    /// <summary>
    /// Appends every indexed item within <paramref name="radius"/> of (<paramref name="x"/>,
    /// <paramref name="z"/>) to <paramref name="into"/>. 2D on X and Z and compared squared — the
    /// same arithmetic as the reference's <c>isPosInRadius</c> (utils.ts:707-717) and the same as
    /// the scan this replaces, so the answer is identical and only the work to reach it differs.
    ///
    /// <para>
    /// Does NOT clear <paramref name="into"/> and does NOT deduplicate: an item lives in exactly
    /// one cell, so a single query cannot return it twice.
    /// </para>
    /// </summary>
    public void Query(float x, float z, float radius, List<T> into)
    {
        Queries++;

        float radiusSquared = radius * radius;

        int minX = CellIndex(x - radius);
        int maxX = CellIndex(x + radius);
        int minZ = CellIndex(z - radius);
        int maxZ = CellIndex(z + radius);

        for (int cx = minX; cx <= maxX; cx++)
        {
            for (int cz = minZ; cz <= maxZ; cz++)
            {
                if (!_cells.TryGetValue(Key(cx, cz), out List<T>? bucket))
                {
                    continue;
                }

                CellsVisited++;

                // Indexed rather than foreach: this is the hottest loop in the server at 150
                // players and a List<T> enumerator on the interface would allocate per cell.
                for (int i = 0; i < bucket.Count; i++)
                {
                    T candidate = bucket[i];
                    (float itemX, float itemZ) = position(candidate);

                    float dx = x - itemX;
                    float dz = z - itemZ;

                    CandidatesTested++;

                    if ((dx * dx) + (dz * dz) <= radiusSquared)
                    {
                        into.Add(candidate);
                    }
                }
            }
        }
    }

    private void RemoveFromCell(long key, T item)
    {
        if (!_cells.TryGetValue(key, out List<T>? bucket))
        {
            return;
        }

        bucket.Remove(item);

        // Empty buckets are dropped so CellCount stays an honest crowd metric and a player who
        // walks across the map does not leave a trail of empty lists behind them.
        if (bucket.Count == 0)
        {
            _cells.Remove(key);
        }
    }

    private long KeyFor(float x, float z) => Key(CellIndex(x), CellIndex(z));

    /// <summary>
    /// Floor division, NOT truncation. <c>(int)(-1f / 300f)</c> is 0, which would put every
    /// negative coordinate between -300 and 0 in the same cell as everything from 0 to 300 — the
    /// classic spatial-hash bug, and this map has negative coordinates (the round-18 spawn point
    /// is x = -32.26).
    /// </summary>
    private int CellIndex(float value) => (int)MathF.Floor(value / cellSize);

    private static long Key(int cx, int cz) => ((long)cx << 32) | (uint)cz;
}

/// <summary>
/// The one live grid of players, plus the boot proof that it answers the same question the
/// brute-force scan did.
/// </summary>
internal static class ZoneSpatialGrid
{
    /// <summary>
    /// ⚠️ <b>OFF-SWITCH (law 10).</b> False restores round 18's exact O(N) registry walk in
    /// <see cref="ZoneVisibility.OnPositionUpdate"/> and its O(N) viewer filter in
    /// <c>Forward</c>. The two paths are proven to agree at every boot by
    /// <see cref="SelfCheck"/>; this exists so that a visibility bug found in the field can be
    /// bisected against the grid in one edit rather than one argument.
    ///
    /// <para>
    /// Recommended ON. It is byte-neutral by construction — see
    /// <see cref="ZoneVisibility.CandidatesFor"/> for the ordering argument, which is the only
    /// place the two paths could have differed.
    /// </para>
    /// </summary>
    internal const bool Enabled = true;

    /// <summary>
    /// 300 units, the reference's <c>_charSpatialMap</c> cell size (<c>zoneserver.ts</c> ~515).
    /// Not tuned, not guessed: taken from the server this one is a port of, so that a crowd that
    /// behaves acceptably there behaves the same way here.
    /// </summary>
    internal const float CellSize = 300f;

    /// <summary>The live index. Positions are read straight off the session every query — see the
    /// grid's remarks on why only the bucket is cached.</summary>
    internal static readonly SpatialGrid<ZoneSession> Players =
        new(CellSize, session => (session.PlayerX, session.PlayerZ));

    /// <summary>
    /// How many random layouts <see cref="SelfCheck"/> compares. Each one is a full grid build
    /// plus a brute-force cross-check of every point against every point, so this is
    /// <c>Layouts × Points²</c> comparisons at boot — kept to a few hundred thousand, which is
    /// milliseconds.
    /// </summary>
    private const int SelfCheckLayouts = 24;

    /// <summary>Points per layout. Above the 150-player target on purpose.</summary>
    private const int SelfCheckPoints = 200;

    /// <summary>
    /// Proves, at every boot and before a client can connect, that a grid query returns EXACTLY
    /// the set the old full scan returned — same members, and (after the ordering rule
    /// <see cref="ZoneVisibility.CandidatesFor"/> applies) in the same order.
    ///
    /// <para>
    /// <b>Why random layouts rather than a fixed fixture.</b> The failure modes of a spatial hash
    /// are all geometric — negative coordinates truncating towards zero instead of flooring, a
    /// radius that spans one more cell than the loop bounds allow, a boundary case where a point
    /// sits exactly on a cell edge. A fixture tests the layout its author thought of. Three of the
    /// four layouts below are deliberately adversarial: one packs every point into a single cell
    /// (the bot-load case), one straddles the origin so half the coordinates are negative, and one
    /// places points exactly on cell boundaries.
    /// </para>
    /// <para>
    /// The seed is FIXED (<c>Random(seed)</c> per layout), so a failure is reproducible and a boot
    /// log line is a real fingerprint rather than a lottery ticket.
    /// </para>
    /// </summary>
    public static void SelfCheck()
    {
        int comparisons = 0;
        var problems = new List<string>();

        for (int layout = 0; layout < SelfCheckLayouts && problems.Count == 0; layout++)
        {
            var random = new Random(1087 + layout);

            // Four regimes, cycled: sprawling map, tight cluster (every point in one cell),
            // origin-straddling (negative coordinates), and exact cell boundaries.
            float spread = (layout % 4) switch
            {
                0 => 4000f,
                1 => 40f,
                2 => 1200f,
                _ => 0f,
            };

            float offset = (layout % 4) == 2 ? 0f : 2000f;

            var points = new (float X, float Z)[SelfCheckPoints];

            for (int i = 0; i < points.Length; i++)
            {
                points[i] = (layout % 4) == 3
                    ? (CellSize * random.Next(-6, 7), CellSize * random.Next(-6, 7))
                    : (offset + (((float)random.NextDouble() * 2f) - 1f) * spread,
                       offset + (((float)random.NextDouble() * 2f) - 1f) * spread);
            }

            var grid = new SpatialGrid<int>(CellSize, i => points[i]);

            for (int i = 0; i < points.Length; i++)
            {
                grid.Track(i);
            }

            var found = new List<int>();

            foreach (float radius in (float[])
                [ZoneVisibility.SpawnRadius, ZoneVisibility.DespawnRadius, 1f, CellSize])
            {
                for (int i = 0; i < points.Length; i++)
                {
                    found.Clear();
                    grid.Query(points[i].X, points[i].Z, radius, found);
                    found.Sort();

                    // The brute-force answer, written the way OnPositionUpdate used to write it.
                    var expected = new List<int>();

                    for (int j = 0; j < points.Length; j++)
                    {
                        float dx = points[i].X - points[j].X;
                        float dz = points[i].Z - points[j].Z;

                        if ((dx * dx) + (dz * dz) <= radius * radius)
                        {
                            expected.Add(j);
                        }
                    }

                    comparisons++;

                    if (!found.SequenceEqual(expected))
                    {
                        problems.Add(
                            $"layout {layout} (spread {spread:0}), radius {radius:0}, point {i} at "
                                + $"({points[i].X:0.0}, {points[i].Z:0.0}): grid returned "
                                + $"{found.Count} item(s), the full scan returned "
                                + $"{expected.Count}. Missing: "
                                + $"[{string.Join(", ", expected.Except(found))}]; extra: "
                                + $"[{string.Join(", ", found.Except(expected))}].");
                        break;
                    }
                }
            }
        }

        if (problems.Count > 0)
        {
            Console.WriteLine(
                "[VIS] ⚠️ spatial-grid self-check FAILED — the grid and the brute-force scan "
                    + "disagree, so visibility would silently differ from round 18. Set "
                    + "ZoneSpatialGrid.Enabled = false until this is fixed. "
                    + string.Join(" ", problems));
            return;
        }

        Console.WriteLine(
            $"[VIS] spatial-grid self-check: {SelfCheckLayouts} layouts × {SelfCheckPoints} "
                + $"points × 4 radii = {comparisons} queries, every one identical to the "
                + $"brute-force scan (cell {CellSize:0}, grid "
                + (Enabled ? "ON" : "OFF — round-18 full scan in use") + ")");
    }
}
