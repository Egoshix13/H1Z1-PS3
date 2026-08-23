namespace LoginServer.Zone;

/// <summary>
/// Zone constants that MUST be identical at every send site. None of these is a free choice;
/// each was paid for in debugging time on the C server.
/// </summary>
internal static class ZoneSettings
{
    /// <summary>
    /// zone_name for SendZoneDetails on the LOGIN path. Settled 2026-08-05.
    ///
    /// "LoginZone" is the KOTK pre-match staging compound, not a stub — 145 object
    /// definitions / 1663 instances in LoginZone.zone (Assets_117.pack). It loads completely
    /// as the menu backdrop; Solo then transfers to <see cref="TransferZoneName"/>.
    ///
    /// An older record marked LoginZone "tested and failed", but it was judged by whether the
    /// PLAYABLE world rendered, which is the wrong criterion for a menu backdrop. That
    /// negative is void.
    /// </summary>
    public const string LoginZoneName = "LoginZone";

    /// <summary>
    /// The playable world, reached via the Solo transfer — **never "Z1"**. Z1 has zero world
    /// files in this build, so a Z1 zone name gives a client that connects, loads nothing, and
    /// reports no useful error. That cost days on the C server.
    /// </summary>
    public const string TransferZoneName = "Z2";

    /// <summary>
    /// Stays Z2-named regardless of zone: Lighting_Z2.txt is the ONLY Lighting_*.txt across
    /// all 256 packs, so there is no LoginZone variant to switch to. Not a confound.
    /// </summary>
    public const string LightingFile = "Lighting_Z2.txt";

    /// <summary>
    /// GameTimeSync time-of-day. The client re-requests GameTimeSync periodically, so this
    /// must be read from here at EVERY send site — one stale literal anywhere makes the sky
    /// drift relative to the rest of the world.
    /// </summary>
    public const ulong GameTime = 43200;

    /// <summary>Companion to <see cref="GameTime"/>. Same rule: one source, every site.</summary>
    public const float CycleSpeed = 0.1f;

    /// <summary>
    /// Sky definition, shared by SendZoneDetails and UpdateWeatherData. The client has no
    /// client-side default — H1Z1.exe contains no sky_*.xml strings at all — so the filename
    /// comes solely from the server.
    /// </summary>
    public const string CloudFile = "sky_Z_Clouds.xml";
}
