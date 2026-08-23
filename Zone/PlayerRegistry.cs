using System.Net;

namespace LoginServer.Zone;

/// <summary>
/// Who is in the zone. The one table of live players, and the only thing in this server that can
/// answer "how many" or "who else".
///
/// <para>
/// <b>Why it is not just a field on the handler.</b> It was one: a private
/// <c>Dictionary&lt;IPEndPoint, ZoneSession&gt;</c> on <see cref="ZonePacketHandler"/>. Nothing
/// outside that class could see it, and the consequences were not theoretical —
/// <see cref="ZoneMatch"/> hardcoded <c>PlayersRemainingCount() =&gt; 1</c> and said so in its own
/// remarks, because "wiring a real count means exposing the handler's session table". Anything
/// that has to speak about players collectively — the remaining-players HUD now, seeing other
/// players next — needs a table it can reach.
/// </para>
///
/// <para>
/// <b>Keyed by remote endpoint</b>, the same key the SOE layer uses for its own session table, so
/// the two cannot drift apart. Add and remove go through here and nowhere else: creation is
/// <see cref="ZonePacketHandler.SessionFor"/> (first sight of an endpoint, or the same endpoint
/// returning on a NEW <c>SoeSession</c> after a client restart), and removal is
/// <see cref="ZonePacketHandler.Forget"/> off <c>SoeServer.SessionRetired</c>.
/// </para>
///
/// <para>
/// <b>THREADING — NO LOCKS, AND THAT IS DELIBERATE.</b> Every path into this table runs inside
/// the zone <c>SoeServer</c>'s datagram handling, which is serialised for its whole duration by
/// that server's <c>_gate</c> semaphore — the receive loop and the 250 ms resend sweep (which is
/// what raises <c>SessionRetired</c> from the reaper) both hold it. One zone port, one
/// <c>SoeServer</c>, one gate: this is single-threaded state, and a plain Dictionary is the
/// honest representation of that. <b>If a second thread is ever given a way in — a timer, a
/// console command, an admin endpoint — this invariant is gone and a Dictionary being enumerated
/// while another thread mutates it is a silent corruption, not an exception.</b> Guard it there,
/// not here.
/// </para>
///
/// <para>
/// Static because the zone is: <c>Program.cs</c> binds one zone port and builds one
/// <see cref="ZonePacketHandler"/>, the same way <see cref="ZoneWorldObjects"/> and
/// <see cref="ZoneNpcs"/> are the one world and the one NPC set.
/// </para>
/// </summary>
internal static class PlayerRegistry
{
    private static readonly Dictionary<IPEndPoint, ZoneSession> ByEndpoint = [];

    /// <summary>
    /// Where the transient ids of LIVE REMOTE PLAYERS start.
    ///
    /// <para>
    /// Transient ids are a per-zone space shared by every entity type, so a new allocator has to
    /// clear every existing one. The full layout, extending the table in
    /// <see cref="ZoneMannequin"/>:
    /// </para>
    /// <code>
    ///            1  local player, AS SEEN BY ITSELF   (ZoneSendSelf.TransientId — see below)
    ///         1..5  fallback NPCs                     (ZoneNpcs, no-data-tree path)
    ///      100..101 fallback vehicles                 (ZoneVehicles)
    ///      200..    fallback decoy players            (ZonePlayers)
    ///     1000..    world ground loot                 (ZoneWorldObjects, ~20,757 today)
    ///  1,001,000..  world doors                       (ZoneWorldObjects, ~1,007,571 today)
    ///  2,001,000..  world vehicles                    (ZoneWorldObjects, capped at +40)
    /// 100,000,000.. the wardrobe ghost                (ZoneMannequin)
    /// 200,000,000.. LIVE REMOTE PLAYERS               (here)
    /// </code>
    /// <para>
    /// <b>200,000,000 rather than something just past the ghost.</b> The ghost's counter is
    /// process-lifetime and never resets, exactly like this one, so the two must not be able to
    /// converge. One ghost is minted per menu entry; 100 million menu entries in one process
    /// lifetime is not reachable, and the gap is stated here so the next allocator does not have
    /// to re-derive it. The ceiling is <c>0x3FFFFFFF</c> (1,073,741,823) — transient ids go out
    /// through the 2-bit-length varint, which encodes <c>value &lt;&lt; 2</c> and wraps SILENTLY
    /// above that. See <see cref="ZoneMannequin"/> for the full argument; this base leaves ~873
    /// million.
    /// </para>
    /// <para>
    /// <b>Monotonic, never recycled</b> — same reason the ghost's is. Recycling hands a NEW player
    /// the id of one that a still-connected client may believe is alive, and the client keys its
    /// entity table on this number: the two would silently become one entity for position and
    /// interaction traffic. At 4 bytes on the wire either way there is nothing to save by reusing.
    /// </para>
    /// <para>
    /// <b>⚠️ This is NOT the id a client is told for ITSELF.</b> <c>ZoneSendSelf</c> sends a
    /// hardcoded 1 and still does — see <see cref="ZoneVisibility"/> for why that is both
    /// byte-neutral and safe. The reference has ONE global id per character used for self and
    /// remote views alike (<c>zoneserver.ts:12471 getTransientId</c>, <c>utils.ts:966</c>); this
    /// server deviates by keeping self at 1, which is a per-client-view fiction the client cannot
    /// detect because the only consumer of a transient id is that client's own entity table.
    /// </para>
    /// </summary>
    private const uint TransientIdBase = 200_000_000;

    /// <summary>Process-lifetime, deliberately not reset per session. See
    /// <see cref="TransientIdBase"/>.</summary>
    private static uint _nextTransientId;

    /// <summary>How many players are connected to the zone right now.</summary>
    public static int Count => ByEndpoint.Count;

    /// <summary>
    /// Every live session.
    ///
    /// <para>
    /// ⚠️ This is the live collection, not a copy — cheap on purpose, since the caller is on the
    /// datagram path. Do not add or remove while walking it. A caller that needs to (the
    /// broadcast paths a later wave brings) must snapshot first.
    /// </para>
    /// </summary>
    public static Dictionary<IPEndPoint, ZoneSession>.ValueCollection Sessions => ByEndpoint.Values;

    /// <summary>The session at this endpoint, if there is one.</summary>
    public static bool TryGet(IPEndPoint remote, out ZoneSession? session) =>
        ByEndpoint.TryGetValue(remote, out session);

    /// <summary>
    /// Records a session, replacing whatever was at that endpoint.
    ///
    /// <para>
    /// Replacement is the reconnect case and is correct: a client that restarts and happens to
    /// reuse its source port arrives as a fresh <c>SoeSession</c>, and the previous run's state
    /// must not be inherited. See the reference-identity check in
    /// <see cref="ZonePacketHandler.SessionFor"/>, which is what decides that.
    /// </para>
    /// </summary>
    public static void Add(ZoneSession session)
    {
        // Minted HERE rather than in the ZoneSession constructor, so that "is in the registry" and
        // "has an id other players can be told about" are the same fact. A session object that
        // never reached the table would otherwise be holding a burnt id.
        if (session.TransientId == 0)
        {
            session.TransientId = TransientIdBase + ++_nextTransientId;
        }

        ByEndpoint[session.Remote] = session;
    }

    /// <summary>Drops the session at an endpoint. True if there was one.</summary>
    public static bool Remove(IPEndPoint remote) => ByEndpoint.Remove(remote);

    /// <summary>
    /// The live session playing a given character id, if any — the reconnect check.
    ///
    /// <para>
    /// Walks the table rather than keeping a second index by character id. The table is at most a
    /// few hundred entries and this runs ONCE per gateway LoginRequest, not per packet; a second
    /// index would be a second thing to keep in step with <see cref="Remove"/> for no measurable
    /// gain. See <c>ZonePacketHandler.AdoptClaimedCharacter</c>.
    /// </para>
    /// </summary>
    public static ZoneSession? PlayingCharacter(ulong characterId, ZoneSession except)
    {
        foreach (ZoneSession session in ByEndpoint.Values)
        {
            if (!ReferenceEquals(session, except)
                && session.Character.CharacterId == characterId)
            {
                return session;
            }
        }

        return null;
    }
}
