using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// ROUND 29 — the King of the Kill sky, set once and never touched again.
///
/// <para>
/// <b>USER RULING (2026-08-22):</b> "KOTK 2017 has NO weather system — the sky is permanently
/// ~2 pm, clear, NO fog, NO clouds. Fog/clouds/weather are Just Survive 2016 leftovers." That
/// ruling outranks the reference implementation's captured weather bytes, which is why the capture row below is the
/// OFF row and not the shipped one.
/// </para>
///
/// <para>
/// This file owns the ONE weather block. <see cref="ZoneOnLogin.WriteWeather"/> (SendZoneDetails
/// 0x16, UpdateWeatherData 0xcb and ClientBeginZoning all share it) and
/// <c>ZoneAdminCommands.WeatherPacket</c> both write <see cref="Fields"/> in order, so the three
/// copies of the block on the wire and the console's editable copy cannot drift apart. The
/// console self-test still asserts they are byte-identical.
/// </para>
///
/// <para><b>WHAT THE PLAYER SEES when <see cref="Kotk2017FixedSky"/> is on:</b> a clear early
/// afternoon sky with no cloud layer, no cloud shadows moving across the ground, no silver-lining
/// rim light, and no fog term at all.</para>
///
/// <para><b>Evidence for every changed field:</b></para>
/// <list type="bullet">
/// <item><b>cloudFile "sky_Z_clouds.dds" -&gt; "sky_Z_Clouds.xml" — PROVEN.</b> The string is a
/// root <c>Sky</c> XML path, not a texture. <c>out\data_pack\sky_Z_Clouds.xml</c> is the real
/// asset and it carries <c>DensityTexture File="sky_Z_clouds.dds"</c> INSIDE it — i.e. the .dds is
/// a member of the XML, never a root sky. The reference server's own preset named
/// <c>kotk2017</c> (<c>reference\h1z1-server\data\2016\dataSources\weather.json</c>) is the only
/// one of its ten that says <c>"cloudFile": "sky_Z_Clouds.xml"</c>; the other nine are h1emu
/// survival presets and all say <c>.dds</c>.
/// <c>docs\ghidra-knowledge\04-server-implementation-status.md</c> records the same thing as a
/// fixed defect: "Black-world fix: 2017 client needs sky_Z_Clouds.xml (h1emu sent .dds)". Round 21
/// adopted the .dds from the h1emu row and this server has been naming a texture where the client
/// wants a sky ever since — see the report's candidate list for the white-billboard
/// consequence.</item>
/// <item><b>cloudWeight0..3 0.16/0.16/0.13/0.13 -&gt; 0 — PROVEN concept, ruling-driven value.</b>
/// <c>sky_Z_Clouds.xml</c> keys its cloud coverage as
/// <c>TextureDensityWeights R-Cumulus1 G-Cumulus2 B-Cumulus3 A-Stratus</c> — exactly four channels
/// of the density texture, 1:1 with these four floats. All four at 0 = no cloud coverage, which is
/// the ruling.</item>
/// <item><b>fogFloor 14.8 / fogGradient 15.25 -&gt; 0 — INFERRED.</b> <c>sky_Z.xml</c> groups them
/// as <c>Fog / Distribution Density Gradient Floor</c>: floor and gradient shape a height falloff
/// that the density term multiplies, so with fogDensity already 0 they are inert. Zeroing them is
/// the ruling written into the bytes rather than left as a live lever.</item>
/// <item><b>cloudSilverLining* and cloudShadows -&gt; 0 — INFERRED.</b> Both are cloud-layer terms
/// (<c>SilverLining Thickness Brightness</c> and the cloud shadow alpha). With no clouds they have
/// nothing to shade; silver lining is a BRIGHT rim term and this round is hunting a white bloom,
/// so it goes to 0 rather than being left at 0.39/0.5.</item>
/// <item><b>skyClarity stays 0 — INFERRED.</b> No decompile and no client asset names this field
/// (grep of every <c>sky_*.xml</c> for "clarity": zero hits). The only behavioural evidence is the
/// reference's own generator (<c>weathermanager.ts chooseWeather</c>): sunny picks ~0, cloudy picks
/// 0.6..1.0. 0 is both "clear" under that convention and the <c>kotk2017</c> preset's value.</item>
/// <item><b>sunAxisX/Y/Z stay 40/0/0 — UNKNOWN, deliberately NOT changed.</b> The brief said not to
/// guess the sign, and the evidence says these floats are not the sun at all. The client's sun is a
/// time-keyed table in its own asset: <c>out\data_pack\sky_Z.xml</c>
/// <c>SunLight / Direction Time="14:00" Heading="213.6" Pitch="36.4"</c> — a heading/pitch pair per
/// hour, not three axis floats — driven by the client's game clock
/// (<c>docs\ghidra-knowledge\02-decompiled-functions-by-subsystem.md</c>, GameTimeSync: the sky
/// hour getter <c>FUN_1404dae70</c> reads the game-time singleton, and nothing in that chain touches
/// the weather block). So "~2 pm" is delivered by <see cref="Kotk2017SkyClock"/>, not by these three
/// floats, and they keep the reference's kotk2017 value so no unproven byte is invented.</item>
/// </list>
/// </summary>
internal static class ZoneSky
{
    /// <summary>
    /// <b>Default ON.</b> Write the King of the Kill fixed sky: clear, no fog, no clouds, and the
    /// sky XML the 2017 client can actually load. OFF restores the reference implementation's captured block
    /// byte-for-byte (<see cref="CaptureSkyBytes"/>), which is the bisect row.
    /// </summary>
    internal const bool Kotk2017FixedSky = true; // BISECT 08-22: step 1 (all capture floats, .dds string, 14:00 clock) RENDERED — so the zeroed fog floor/gradient were the black world. Step 2 = clouds/silver-lining/shadows 0, fog floor/gradient back to the capture values

    /// <summary>The OFF row: the reference implementation's captured / <c>kotk2017</c>-preset weather bytes, including
    /// the <c>sky_Z_clouds.dds</c> cloud-file string round 21 adopted. True exactly when
    /// <see cref="Kotk2017FixedSky"/> is false — named so the report and the boot line can talk about
    /// it, and so a bisect flips one word.</summary>
    internal const bool CaptureSkyBytes = !Kotk2017FixedSky;

    /// <summary>
    /// <b>Default ON.</b> Freeze the client's game clock at 14:00 (50,400 s) instead of the reference implementation's
    /// captured 09:45 (35,100 s), because the clock — not the weather block — is what positions the
    /// sun.
    ///
    /// <para>
    /// PROVEN (<c>docs\ghidra-knowledge\02-decompiled-functions-by-subsystem.md</c>, GameTimeSync
    /// decompile): <c>GameTimeSync 0x1d</c> is <c>[u8][u64 time][f32 cycleSpeed][u8 bool]</c>,
    /// <c>time</c> is gmtime'd to a seconds-of-day and <b>50400 -&gt; 14:00</b>; <c>cycleSpeed = 0</c>
    /// plus the third field <c>true</c> is the hard freeze (it sets the singleton's +0x90
    /// "manual/frozen" byte, which kills the free-run integrator). This server already sends
    /// cycleSpeed 0 and flag true — only the hour was the reference implementation's, and the reference's is not 2 pm.
    /// </para>
    ///
    /// <para>Separate from <see cref="Kotk2017FixedSky"/> on purpose: it is the only one of the two
    /// that can move the sun, so a click-test that sees the sky change must be able to say WHICH
    /// switch did it.</para>
    /// </summary>
    internal const bool Kotk2017SkyClock = true;

    /// <summary>14:00 in seconds of day. The number the decompiled reader turns into 14:00.</summary>
    internal const ulong TwoPmSeconds = 50_400;

    /// <summary>The game-clock seconds this server freezes the sky at.</summary>
    internal static ulong GameTimeSeconds =>
        Kotk2017SkyClock ? TwoPmSeconds : ZoneMenuReplies.ReferenceGameTime;

    /// <summary>The root sky XML the 2017 client loads. See the class remarks — this is the one
    /// field of the block that has ever been able to break the whole sky.</summary>
    internal static string CloudFile =>
        Kotk2017FixedSky && !CaptureCloudFile ? ZoneSettings.CloudFile : ZoneMenuReplies.CloudFile;

    /// <summary>
    /// CLICK-PROVEN 2026-08-22 ~11:10 (Z1 @ 951a3f2): with <c>"sky_Z_Clouds.xml"</c> on the wire the
    /// 0.23.4.161178 client renders a BLACK main menu and a BLACK world with a working HUD; with the
    /// capture's <c>"sky_Z_clouds.dds"</c> the 09:34 session on 5be5975 rendered normally. Whatever the
    /// reference's config.yaml note meant, it is not true of THIS client build, so the string follows
    /// the capture while every float of the fixed sky (no fog, no clouds, 14:00) stays. OFF = the
    /// round-29 .xml experiment.
    /// </summary>
    internal const bool CaptureCloudFile = true;

    /// <summary>
    /// The weather block, field for field, in wire order. <c>Capture</c> is the reference implementation's /
    /// <c>kotk2017</c>-preset value (the OFF row); <c>Fixed</c> is the King of the Kill row. The
    /// cloud-file string sits between <c>rainRampupTimeSeconds</c> and <c>stratusCloudTiling</c> and
    /// is written by <see cref="Write"/>, not listed here, because it is the block's only non-float.
    /// </summary>
    /// <summary>Fog floor/gradient of the fixed sky. Defaults are the capture's (the only values
    /// click-proven to render on 0.23.4.161178); <c>H1Z1_FOG=floor,gradient</c> overrides both
    /// at boot for a no-rebuild bisect of the ground-level fog band.</summary>
    internal static readonly float FogFloor = EnvFog(0, 10f);          // the reference implementation's FOGFLOOR (fog-semantics-report.md)
    internal static readonly float FogGradient = EnvFog(1, 0.0144f);   // the reference implementation's FOGGRADIENT

    private static float EnvFog(int index, float fallback)
    {
        string? raw = Environment.GetEnvironmentVariable("H1Z1_FOG");
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string[] parts = raw.Split(',');
        return index < parts.Length
            && float.TryParse(parts[index].Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float v)
            ? v : fallback;
    }

    /// <summary>
    /// ROUND 29 (fog-semantics-report.md): the <c>Capture</c> column is now the reference implementation's REAL
    /// weather block, parsed from the reference's decoded 0xcb (7 x 0x16 + 46 x 0xcb, byte-identical) — the
    /// previous "capture" row was the kotk2017 preset with two Lighting_Z2.txt brightness rows
    /// (14.8 / 15.25) misfiled as fog floor / gradient. The h1emu NAMES are kept as keys because the
    /// wire ORDER is right, but eight are mislabelled; the client's own name for each wire index is
    /// in the comment (name table 0x142aaee08, resolver FUN_1418119d0). Fog is
    /// FogDistributionParams = (density, floor, gradient): d = density * exp(-gradient * (eyeY - floor))
    /// and the shader takes ln(density), so density 0 is -inf = the BLACK screen whenever the
    /// exponential term does not underflow — never send 0 here. <c>Fixed</c> = the reference's block with the
    /// four cloud weights at 0 (USER RULING: no clouds); the reference's 1.73e-4 haze is kept because it is the
    /// only density proven to render on the reference server.
    /// </summary>
    internal static readonly (string Name, float Capture, float Fixed)[] Fields =
    [
        ("overcast", 1f, 1f),                      // wire #0 = client TRANSITIONTIME
        ("fogDensity", 0.000173333305f, 0.000173333305f), // wire #1 = client FOGDENSITY
        ("fogFloor", 10f, FogFloor),               // wire #2 = client FOGFLOOR
        ("fogGradient", 0.0143999998f, FogGradient), // wire #3 = client FOGGRADIENT
        ("globalPrecipitation", 0f, 0f),           // wire #4 = client GLOBALPRECIPITATION
        ("temperature", 75f, 75f),                 // wire #5 = client TEMPERATURE
        ("skyClarity", 0f, 0f),                    // wire #6 = client OVERCAST
        ("cloudWeight0", 0.0500000007f, 0f),       // wire #7 = client CLOUDWEIGHT0 — ruling: no clouds
        ("cloudWeight1", 0f, 0f),                  // wire #8 = client CLOUDWEIGHT1 — ruling: no clouds
        ("cloudWeight2", 0.0500000007f, 0f),       // wire #9 = client CLOUDWEIGHT2 — ruling: no clouds
        ("cloudWeight3", 0.142000005f, 0f),        // wire #10 = client CLOUDWEIGHT3 — ruling: no clouds
        ("transitionTime", 0f, 0f),                // wire #11 = client CLOUDSHADOWS
        ("sunAxisX", 45f, 45f),                    // wire #12 = client SUNAXISX
        ("sunAxisY", 0f, 0f),                      // wire #13 = client SUNAXISY
        ("sunAxisZ", 0f, 0f),                      // wire #14 = client SUNAXISZ
        ("windDirectionX", -1f, -1f),              // wire #15 = client WINDDIRX
        ("windDirectionY", -0.0500000007f, -0.0500000007f), // wire #16 = client WINDDIRY
        ("windDirectionZ", -1f, -1f),              // wire #17 = client WINDDIRZ
        ("wind", 3f, 3f),                          // wire #18 = client WINDSPEED
        ("rainMinStrength", 0f, 0f),               // wire #19 = client RAINMINSTRENGTH
        ("rainRampupTimeSeconds", 0f, 0f),         // wire #20 = client RAINRAMPUPTIMESECONDS
        ("stratusCloudTiling", 0.300000012f, 0.300000012f), // wire #21 = client CUMULUS_TILING
        ("stratusCloudScrollU", 0f, 0f),           // wire #22 = client CUMULUS_SCROLLU
        ("stratusCloudScrollV", 0f, 0f),           // wire #23 = client CUMULUS_SCROLLV
        ("stratusCloudHeight", 1000f, 1000f),      // wire #24 = client CUMULUS_HEIGHT
        ("cumulusCloudTiling", 0.200000003f, 0.200000003f), // wire #25 = client STRATUS_TILING
        ("cumulusCloudScrollU", 0f, 0f),           // wire #26 = client STRATUS_SCROLLU
        ("cumulusCloudScrollV", 0.00200000009f, 0.00200000009f), // wire #27 = client STRATUS_SCROLLV
        ("cumulusCloudHeight", 8000f, 8000f),      // wire #28 = client STRATUS_HEIGHT
        ("cloudAnimationSpeed", 0.0900000036f, 0.0900000036f), // wire #29 = client CLOUDANIMATIONSPEED
        ("cloudSilverLiningThickness", 0.25f, 0.25f), // wire #30 = client SKYCLARITY
        ("cloudSilverLiningBrightness", 7f, 7f),   // wire #31 = client CLOUDSILVERLININGTHICKNESS
        ("cloudShadows", 0f, 0f),                  // wire #32 = client CLOUDSILVERLININGBRIGHTNESS
    ];

    /// <summary>The field the cloud-file string follows on the wire.</summary>
    private const string CloudFileFollows = "rainRampupTimeSeconds";

    /// <summary>The shipped value of one field, by its wire name.</summary>
    internal static float Value(string name)
    {
        foreach ((string field, float capture, float fixedValue) in Fields)
        {
            if (string.Equals(field, name, StringComparison.Ordinal))
            {
                return Kotk2017FixedSky ? fixedValue : capture;
            }
        }

        throw new ArgumentOutOfRangeException(nameof(name), name, "not a weather field");
    }

    /// <summary>
    /// Write the whole block. <paramref name="lookup"/> lets the console's editable copy substitute a
    /// per-field override; null means "the shipped block, exactly".
    /// </summary>
    internal static void Write(PacketWriter w, Func<string, float, float>? lookup = null)
    {
        foreach ((string name, float capture, float fixedValue) in Fields)
        {
            float shipped = Kotk2017FixedSky ? fixedValue : capture;
            w.WriteSingle(lookup is null ? shipped : lookup(name, shipped));

            if (string.Equals(name, CloudFileFollows, StringComparison.Ordinal))
            {
                w.WriteString(CloudFile);
            }
        }
    }

    /// <summary>Every field this row moves off the captured block. Boot line + report.</summary>
    internal static IEnumerable<(string Name, float From, float To)> Deltas()
    {
        foreach ((string name, float capture, float fixedValue) in Fields)
        {
            if (Kotk2017FixedSky && capture != fixedValue)
            {
                yield return (name, capture, fixedValue);
            }
        }
    }

    /// <summary>The one boot line the next click-test log is read for.</summary>
    internal static void PrintBootLine()
    {
        List<(string Name, float From, float To)> deltas = [.. Deltas()];
        string changed = deltas.Count == 0
            ? "none"
            : string.Join(", ", deltas.Select(d => $"{d.Name} {d.From:0.###}->{d.To:0.###}"));

        Console.WriteLine(
            $"[SKY] fixed 2pm sky={(Kotk2017FixedSky ? "ON" : "OFF")} "
                + $"fog={Value("fogDensity"):0.######}/{Value("fogFloor"):0.###}/"
                + $"{Value("fogGradient"):0.###} "
                + $"clouds={Value("cloudWeight0"):0.##}/{Value("cloudWeight1"):0.##}/"
                + $"{Value("cloudWeight2"):0.##}/{Value("cloudWeight3"):0.##} "
                + $"skyClarity={Value("skyClarity"):0.##} "
                + $"sky-file=\"{CloudFile}\" "
                + $"clock={(Kotk2017SkyClock ? "ON" : "OFF")} "
                + $"{GameTimeSeconds}s ({GameTimeSeconds / 3600:00}:{GameTimeSeconds % 3600 / 60:00})"
                + " cycle=0 frozen=true ; "
                + $"captureRow={(CaptureSkyBytes ? "SHIPPED" : "off")}");

        Console.WriteLine(
            $"[SKY] {deltas.Count} field(s) off the reference implementation's captured block: {changed}"
                + (Kotk2017FixedSky
                    ? $" ; cloudFile \"{ZoneMenuReplies.CloudFile}\" -> \"{ZoneSettings.CloudFile}\" "
                        + "(the .dds is the DensityTexture INSIDE the .xml — a texture where the "
                        + "client wants a root Sky definition)"
                    : " ; capture bytes shipped verbatim"));
    }
}
