namespace LoginServer.Zone;

/// <summary>
/// <b>THE SELF-GUARD — round 22. "My own character never disappears."</b>
///
/// <para>
/// One assertion, in front of every packet this server can send that DELETES a character from a
/// client's world: if the guid names the receiving session's OWN character, the packet is dropped
/// and the attempt is logged loudly. Nothing here decides WHEN a remove is right; it only makes
/// one specific wrong answer unrepresentable.
/// </para>
///
/// <para>
/// <b>Why an assertion rather than a fix to one call site.</b> This project has paid for this
/// class of bug three times over. The TypeScript reference logged it in its own words on
/// 2026-08-14 — <c>[RemovePlayer] deleteEntity 0xf3021b3a10d46e8c -&gt; allWithSpawned</c>,
/// "<i>that guid is the PLAYER's characterId, not the chute's</i>" (HANDOFF.md, round 7) — and the
/// client died on the spot. <c>ZoneMannequin</c>'s own remarks say "this project has a history of
/// wrong-target <c>Character.RemovePlayer</c> bugs". HANDOFF names the symptom the "long-standing
/// character frequently disappears bug". A guard that closes the whole class is worth more than a
/// fix to whichever site did it last.
/// </para>
///
/// <para>
/// <b>It is not theoretical in THIS server.</b> See <see cref="IdentityByCharacterId"/> for the
/// live path, which the 2026-08-20 19:35 click test's own log shows the server standing one gate
/// away from.
/// </para>
///
/// <para>
/// A separate file rather than more lines in <c>ZoneVisibility</c> because three other agents'
/// files call into it this round, and because it must be readable in one screen: a guard nobody
/// can read is a guard nobody trusts.
/// </para>
/// </summary>
internal static class ZoneSelfGuard
{
    /// <summary>
    /// <b>OFF-SWITCH (law 10) — the guard itself.</b> True: remove/hide packets are checked
    /// against the receiving client's own character id and refused if they match. False: exactly
    /// the pre-round-22 behaviour, where nothing checks and <see cref="RemoveFor"/> is a plain
    /// call to <see cref="ZoneInteraction.Remove"/>.
    /// </summary>
    internal const bool Enabled = true;

    /// <summary>
    /// <b>OFF-SWITCH (law 10) — compare session identity by CHARACTER ID, not by reference.</b>
    /// True: <see cref="IsSameCharacter"/> treats two <see cref="ZoneSession"/> objects carrying
    /// the same <c>Character.CharacterId</c> as one player. False: the pre-round-22 behaviour,
    /// <c>ReferenceEquals</c> only.
    ///
    /// <para>
    /// <b>THE LIVE SELF-REMOVAL PATH, and the 19:35 click test's own log is the evidence.</b>
    /// <c>PlayerRegistry</c> is keyed by ENDPOINT and <c>CharacterRoster</c> mints identity per
    /// LOGIN endpoint, so one player on two sockets is two <c>ZoneSession</c> objects pointing at
    /// ONE <c>PlayerCharacter</c>. From <c>a retained server log</c> line 7749:
    /// </para>
    /// <code>
    /// [VIS] reconnect: character 0xf3021b3a10d46e8c "Mix" claimed by 127.0.0.1:63395
    ///       while 127.0.0.1:53417 still held it - retiring the old session
    /// </code>
    /// <para>
    /// With reference-only identity those two sessions are "other" to each other. The ONLY thing
    /// that stopped this run producing a self-removal is that the new session had not been
    /// world-released when the old one was retired — a timing accident, not a design. Released,
    /// <c>ZoneVisibility.EnsureSpawned(viewer: new, subject: old)</c> puts the session's OWN
    /// character id into its OWN <c>SpawnedPlayers</c> and sends it an <c>AddLightweightPc</c> of
    /// itself (distance zero: same character, same position, well inside the 310-unit spawn
    /// radius), and <c>ZoneVisibility.Forget(old)</c> then sends that same client
    /// <c>Character.RemovePlayer</c> <b>for its own character id</b>. That is the reference's
    /// 2026-08-14 crash, reachable here, on any reconnect — and a menu → world transfer that lands
    /// on a new source port looks exactly like a reconnect.
    /// </para>
    /// </summary>
    internal const bool IdentityByCharacterId = true;

    /// <summary>
    /// How many times the guard has refused a packet this process. Read by the boot self-check and
    /// by the per-session click-test fingerprint. It must be 0 in every healthy run: a non-zero
    /// value is a caller bug that the guard merely hid from the player.
    /// </summary>
    internal static int Refusals;

    /// <summary>
    /// Set only while <see cref="SelfCheck"/> runs. The self-check deliberately trips the guard,
    /// and a click test greps for the refusal line - two REFUSED lines at every boot would make
    /// that grep useless.
    /// </summary>
    private static bool Silent;

    /// <summary>
    /// <b>Are these two sessions the same PLAYER?</b> Reference equality plus — behind
    /// <see cref="IdentityByCharacterId"/> — character-id equality. Every "skip myself" test on a
    /// path that can spawn or remove a character goes through here, so they cannot disagree about
    /// who "myself" is.
    /// </summary>
    public static bool IsSameCharacter(ZoneSession a, ZoneSession b) =>
        ReferenceEquals(a, b)
            || (IdentityByCharacterId && a.Character.CharacterId == b.Character.CharacterId);

    /// <summary>
    /// <b>THE ASSERTION.</b> Returns <c>true</c> when the send must NOT happen because the guid
    /// names <paramref name="viewer"/>'s own character.
    ///
    /// <para>
    /// One line per refusal at NORMAL level, naming the call site: a refusal means a caller
    /// computed a target it should never have computed, and that caller is the bug. The guard only
    /// stops the player seeing it.
    /// </para>
    /// </summary>
    /// <param name="viewer">The client the packet would be sent to.</param>
    /// <param name="characterId">The guid the packet would delete.</param>
    /// <param name="site">Call site, short and greppable.</param>
    public static bool WouldHideSelf(ZoneSession viewer, ulong characterId, string site)
    {
        if (!Enabled || viewer.Character.CharacterId != characterId)
        {
            return false;
        }

        Refusals++;

        if (Silent)
        {
            return true;
        }

        Console.WriteLine(
            $"[VIS] self-guard REFUSED a remove/hide packet addressed to {viewer.Remote} that "
                + $"named that session's OWN character 0x{characterId:x16} "
                + $"(\"{viewer.Character.Name}\") - call site: {site}. The player would have "
                + "vanished from their own screen. This is a bug in the CALLER, not here; the "
                + "packet was dropped. See ZoneSelfGuard.");

        return true;
    }

    /// <summary>
    /// <c>Character.RemovePlayer</c> for one viewer, through the guard. Returns <c>null</c> when
    /// the guard refused; callers append only non-null results.
    /// </summary>
    public static byte[]? RemoveFor(ZoneSession viewer, ulong characterId, string site) =>
        WouldHideSelf(viewer, characterId, site) ? null : ZoneInteraction.Remove(characterId);

    /// <summary>
    /// Boot self-check. Proves offline that the guard refuses a session's own id, passes a foreign
    /// id, and that <see cref="IsSameCharacter"/> sees through two distinct session objects
    /// carrying one character — the exact shape of the reconnect bug. One line, so a click test can
    /// read the guard's state without needing a repro.
    /// </summary>
    public static void SelfCheck()
    {
        ZoneSession probe = Probe(1, 0x7100000000000abcUL, "GuardProbe");
        ZoneSession twin = Probe(2, 0x7100000000000abcUL, "GuardProbe");
        ZoneSession other = Probe(3, 0x7100000000000abdUL, "Someone");

        int before = Refusals;
        Silent = true;

        bool refusedOwn = WouldHideSelf(probe, 0x7100000000000abcUL, "self-check");
        bool allowedOther = !WouldHideSelf(probe, 0x7100000000000abdUL, "self-check");
        bool nullOnRefusal = RemoveFor(probe, 0x7100000000000abcUL, "self-check") is null;
        bool packetOnAllow = RemoveFor(probe, 0x7100000000000abdUL, "self-check") is { Length: 33 };
        bool twinsAreOne = IsSameCharacter(probe, twin);
        bool othersAreNot = !IsSameCharacter(probe, other);

        // The self-check's own deliberate refusals must not be mistaken for a live one.
        Refusals = before;
        Silent = false;

        bool ok = refusedOwn && allowedOther && nullOnRefusal && packetOnAllow && twinsAreOne
            && othersAreNot;

        Console.WriteLine(
            $"[VIS] self-guard self-check {(ok ? "OK" : "WRONG")} - own id refused={refusedOwn}, "
                + $"foreign id allowed={allowedOther}, RemoveFor(self)=null {nullOnRefusal}, "
                + $"RemoveFor(other)=33B {packetOnAllow}, two sessions on one character read as "
                + $"the same player={twinsAreOne}, two characters do not={othersAreNot} "
                + $"(Enabled={Enabled}, IdentityByCharacterId={IdentityByCharacterId})");
    }

    /// <summary>
    /// A session-shaped probe for <see cref="SelfCheck"/>. Offline: no socket is bound, nothing is
    /// registered, and the two twins deliberately differ ONLY in endpoint — which is exactly the
    /// reconnect shape <see cref="IdentityByCharacterId"/> exists for.
    /// </summary>
    private static ZoneSession Probe(int port, ulong characterId, string name) =>
        new(
            new Soe.SoeSession(
                new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, port),
                sessionId: (uint)port,
                protocolName: "ExternalGatewayApi_3",
                Soe.SessionParameters.Default,
                useEncryption: false),
            new Login.PlayerCharacter { CharacterId = characterId, Name = name });
}
