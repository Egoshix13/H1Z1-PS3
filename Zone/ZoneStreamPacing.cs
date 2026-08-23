using System.Runtime.CompilerServices;

namespace LoginServer.Zone;

/// <summary>
/// The world stream's ORDER and its CLOCK, kept out of <see cref="ZoneWorldStream"/> so that file
/// stays about the release gate.
///
/// <para>
/// <b>What this file is answering.</b> Round 18 recorded, as a named gap, that "movement fan-out
/// queues behind the world stream ~30 s on a fresh client (backlog drain, expect choppy remotes
/// right after release)". The round-21 measurement (out\wave20260821\stream-report.md) says the
/// world stream is NOT that backlog — at the Z2 arrival it is 375 entities / 72,747 B / ~150
/// datagrams and it drains in 766 ms, against ~2,690 datagrams (1.27 MB, 92% of it one
/// DynamicAppearance packet) that go out BEFORE the client has even said ClientIsReady. The
/// backlog is real; the world stream is 5% of it.
/// </para>
/// <para>
/// So nothing here is a rescue. What it does is make the world stream's share of the pipe
/// <i>bounded and deterministic</i> — three limits per sweep instead of one, and a floor on the
/// interval between sweeps — and make the first thing the player sees the thing they are standing
/// next to. Every packet's bytes are untouched: this file changes ORDER and TIMING only.
/// </para>
///
/// <para>
/// <b>The cadence is the reference's, not an invention.</b>
/// </para>
/// <list type="bullet">
/// <item><c>zoneserver.ts:6803-6819</c> <c>spawnCellObjectsForClient</c> — "yielding every N
/// entities so ACKs can flow back before the SOE output window fills up", with
/// <c>batchSize = ping &gt; 300 ? 10 : ping &gt; 100 ? 25 : 50</c> and an
/// <c>await new Promise(setImmediate)</c> between batches. 50 is the healthy-ping figure and is
/// <see cref="ZoneWorldStream.StreamBudgetPerSweep"/>.</item>
/// <item><c>zoneserver.ts:11957</c> <c>WORLD_TICK_MS = 200</c> with <c>runClientTick</c>
/// (zoneserver.ts:11896) — the reference runs its per-client world work off a SERVER TICK, and the
/// comment on that method is explicit: "Called from the server tick — NOT from packet handlers."
/// This server has no such tick and streams off the inbound position update, so a 20 Hz client
/// would get twice the streaming rate of a 10 Hz one purely by talking more.
/// <see cref="ZoneWorldStream.MinSweepIntervalMs"/> is that tick expressed as a floor, which is the
/// closest thing to the reference's cadence that a packet-clocked server can have.</item>
/// <item><c>zoneserver.ts:11913</c> — heavy world scans gated on <c>getDistance2d &gt;= 10</c>,
/// already ported as <c>ZoneWorldStream.RescanDistance</c>.</item>
/// </list>
///
/// <para>
/// <b>There is no pending QUEUE, and that is deliberate.</b> Every sweep recomputes
/// <c>ZoneWorldObjects.Near</c> from the player's current position, so an entity the player walked
/// away from before it was ever sent simply stops appearing in the candidate list, and one that
/// comes into range later starts appearing. A materialised queue would have to be pruned and
/// re-sorted on every step to stay correct; recomputing is what makes the correctness free. The
/// only persistent state is <c>ZoneSession.SpawnedEntities</c> — what the client HAS — which is
/// the reference's <c>client.spawnedEntities</c> and keeps its semantics unchanged.
/// </para>
/// </summary>
internal static class ZoneStreamPacing
{
    /// <summary>
    /// Per-session pacing and entry-burst accounting.
    ///
    /// <para>
    /// Held in a <see cref="ConditionalWeakTable{TKey,TValue}"/> rather than as fields on
    /// <c>ZoneSession</c> on purpose: nine agents are editing that file in this wave, and a table
    /// keyed on the session costs one lookup per sweep and zero merge conflicts. It also cannot
    /// outlive the session — the entry is collected with it.
    /// </para>
    /// </summary>
    internal sealed class StreamState
    {
        /// <summary><see cref="Environment.TickCount64"/> of the last sweep that actually sent
        /// something. 0 = no sweep yet, which must never be throttled.</summary>
        public long LastSweepMs;

        /// <summary>Wall clock at the release moment — the zero of the entry burst.</summary>
        public long EntryStartMs;

        public int EntryEntities;

        public int EntryBytes;

        public int EntrySweeps;

        /// <summary>How many entities the synchronous initial ring sent inside the release reply
        /// itself, before any budget applied.</summary>
        public int RingEntities;

        public int RingBytes;

        public int EntryLoot;

        public int EntryDoors;

        public int EntryVehicles;

        /// <summary>True once the entry burst's one-line verdict has been printed. The line is
        /// worth exactly once per entry, not once per sweep that happens to end empty.</summary>
        public bool EntryReported;

        /// <summary>Sweeps skipped by the interval floor. Diagnostic: a large number against a
        /// short drain means the floor is doing nothing, a large number against a long drain means
        /// the floor IS the drain.</summary>
        public int ThrottledSweeps;

        /// <summary>
        /// ROUND 22, one field, for the <c>[WORLD] cell-empty</c> / <c>cell-repopulated</c>
        /// fingerprint: is this session currently standing where the stream finds NOTHING in
        /// range? The user's report — "the player model disappears when it doesn't have objects
        /// around it" — is a claim about exactly this state, and until now no log line named it,
        /// so no click test could be anchored on when it started and stopped. Null = not yet
        /// known. See <c>ZoneWorldStream.Pass</c>.
        /// </summary>
        public bool? CellEmpty;
    }

    private static readonly ConditionalWeakTable<ZoneSession, StreamState> States = [];

    /// <summary>The pacing state for a session, created on first use.</summary>
    public static StreamState Of(ZoneSession session) => States.GetOrCreateValue(session);

    /// <summary>
    /// Starts a fresh entry burst. Called from the release branch, and it RESETS rather than
    /// creates: a world transfer gives one session a second release, and carrying the first
    /// entry's counters into the second would make both lines lies.
    /// </summary>
    public static StreamState BeginEntry(ZoneSession session)
    {
        StreamState state = Of(session);

        state.LastSweepMs = 0;
        state.EntryStartMs = Environment.TickCount64;
        state.EntryEntities = 0;
        state.EntryBytes = 0;
        state.EntrySweeps = 0;
        state.RingEntities = 0;
        state.RingBytes = 0;
        state.EntryLoot = 0;
        state.EntryDoors = 0;
        state.EntryVehicles = 0;
        state.EntryReported = false;
        state.ThrottledSweeps = 0;

        return state;
    }

    /// <summary>
    /// Orders the candidates a sweep may send.
    ///
    /// <para>
    /// <c>ZoneWorldObjects.Near</c> already returns strict nearest-first. Preserve that property:
    /// an item under the player's feet must never wait behind a door or vehicle merely because all
    /// three occupy the same building-sized band. Kind is used only for an exact distance tie.
    /// </para>
    /// <para>
    /// The earlier 16-unit bands allowed a door 15 m away to precede loot 1 m away. That made a
    /// newly approached pickup locally visible late even though every actual PlayerSelect request
    /// was accepted immediately. Strict distance removes that readiness window without changing
    /// budgets or packet shapes.
    /// </para>
    /// <para>
    /// <b>The comparison is total and the fallback is the input index</b>, so the order is a pure
    /// function of the player position and the world rather than of hash order — which is what
    /// makes a run reproducible and a dump comparable.
    /// </para>
    /// </summary>
    public static List<WorldEntity> Order(List<WorldEntity> nearestFirst, float x, float z)
    {
        if (!ZoneWorldStream.NearestFirst || nearestFirst.Count < 2)
        {
            return nearestFirst;
        }

        var keyed =
            new List<(float DistanceSquared, int Rank, int Index, WorldEntity Entity)>(
                nearestFirst.Count);

        for (int index = 0; index < nearestFirst.Count; index++)
        {
            WorldEntity entity = nearestFirst[index];
            float dx = entity.X - x;
            float dz = entity.Z - z;
            float distanceSquared = (dx * dx) + (dz * dz);

            keyed.Add((distanceSquared, KindRank(entity.Kind), index, entity));
        }

        keyed.Sort(static (left, right) =>
        {
            int byDistance = left.DistanceSquared.CompareTo(right.DistanceSquared);
            if (byDistance != 0) { return byDistance; }

            int byKind = left.Rank.CompareTo(right.Rank);
            if (byKind != 0) { return byKind; }

            return left.Index.CompareTo(right.Index);
        });

        var ordered = new List<WorldEntity>(keyed.Count);
        foreach ((float _, int _, int _, WorldEntity entity) in keyed)
        {
            ordered.Add(entity);
        }

        return ordered;
    }

    /// <summary>Vehicle 0, door 1, everything else 2 — see <see cref="Order"/>.</summary>
    private static int KindRank(WorldEntityKind kind) => kind switch
    {
        WorldEntityKind.Vehicle => 0,
        WorldEntityKind.Door => 1,
        _ => 2,
    };
}
