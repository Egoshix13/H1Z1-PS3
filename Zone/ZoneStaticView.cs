using LoginServer.Login;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// The KOTK main menu: <c>StaticViewRequest</c> (0xea 0x01 0x00) in, <c>StaticViewReply</c>
/// (0xea 0x02 0x00) out. Both opcodes are u8 + u16 little-endian sub-id — see the note in
/// <see cref="ZonePacketHandler"/> for why the request is NOT the two-byte form the schema packs.
///
/// **The client asks the server where to put the menu camera.** Every menu screen sends one
/// request naming a viewpoint (<c>kotkdefault</c>, <c>kotkcharacter</c>, …) and then waits. An
/// unanswered request is not an error and does not blank anything — the sender
/// (<c>FUN_140aa4530</c>, 43 instructions) only stores the name and posts the packet, so an
/// unanswered screen simply inherits whatever camera was up. That is why leaving a viewpoint out
/// of <see cref="Viewpoints"/> is a safe default rather than a hole.
///
/// The reply is applied by <c>FUN_140aa4020</c> -> <c>FUN_140aa45f0</c>, both read off the binary.
/// Three things about it are derived, not guessed, and all three have to be right at once or the
/// screen shows nothing:
///
/// <list type="number">
/// <item><b><c>unk_f32_3</c> is the FIELD OF VIEW, in degrees.</b> The mode-0x26 camera
///   constructor <c>FUN_1406e51d0</c> defaults camera+0x160 to 55.0f and the apply overwrites
///   exactly that slot. A zero FOV renders nothing at all.</item>
/// <item><b><c>enabled_flag</c> HIDES THE PLAYER.</b> See <see cref="ShowSubject"/>.</item>
/// <item><b><c>state</c> must be 0.</b> Anything else takes the error branch and logs
///   "Request static view failed" client-side.</item>
/// </list>
///
/// The camera geometry, from <c>FUN_140aa4020</c> (the sines and cosines are calls to
/// <c>FUN_140d61f10</c> / <c>FUN_140d60b40</c>):
///
/// <code>
///   A   = yaw_base + yaw_offset                 // SUMMED — the split between them is free
///   eye = target + distance * ( cos(pitch)*sin(A), sin(pitch), cos(pitch)*cos(A) )
/// </code>
///
/// <para>
/// <b>2026-08-21 (round 21 camera-re) — what the camera then does, from
/// <c>FUN_1406e6070</c>, the mode-0x26 camera's per-frame update.</b> It does NOT look at
/// <c>target</c>. It parks the eye at the computed position and then, every frame,
/// <b>aims at the local player</b>: <c>yaw = atan2(dx,dz) + aim_side</c>,
/// <c>pitch = atan2(dy,|dxz|) + aim_up</c>, lens = <c>fov</c>. A separate job of
/// <c>yaw_base</c> is to turn the CHARACTER: <c>camera+0x164</c> is fed to
/// <c>FUN_140534270</c>, which rebuilds the player's world rotation as a pure yaw. So
/// <c>yaw_base</c> is the subject's heading and, via the eye offset, the bearing the camera
/// stands on — never the direction it looks. Full derivation and the field table:
/// <c>docs/ghidra-knowledge\05-staticview-camera.md</c>.
/// </para>
/// Everything in
/// <see cref="Shot"/> is phrased the way a shot is actually composed — where the subject stands,
/// where the camera goes, and where it points — and <see cref="Compose"/> inverts that into the
/// three fields the client wants.
///
/// <para>
/// <b>2026-08-15 — THE CALIBRATION IS NOW THE TS SERVER'S, ROUND-16 STATE.</b> The geometry
/// above is unchanged and stays this file's own (<see cref="Compose"/> is character-for-character
/// what <c>classes/staticview.ts compose()</c> does — the two were written independently and
/// agree, which is the check that both are right). What has been imported is the CALIBRATION:
/// the per-screen distances, lenses, aim heights and frame positions that seven rounds of
/// click-tests and frame measurements against <c>out/reference_stills/menu_spec/</c> settled on
/// the TS side. Each is cited at its own constant.
/// </para>
/// <para>
/// One MECHANISM came with them, and it is the reason the numbers transfer at all:
/// <c>unk_f32_1</c>/<c>unk_f32_2</c> are an AIM-OFFSET PAIR, not spare fields. See
/// <see cref="ComputeAimOffsets"/>. This file used to send 0/0 for both and compose its
/// off-centre framing purely out of <see cref="Shot.OffCentre"/>; that still works and is still
/// what the non-mannequin fallback table does, but every TS framing number is expressed against
/// the offset pair, so importing them without the pair would import nothing.
/// </para>
/// </summary>
internal static class ZoneStaticView
{
    /// <summary>
    /// <b><c>enabled_flag</c> is a hide-the-player flag. It must be 0, or the menu has no
    /// subject in it.</b> Derived from the client binary, not observed.
    ///
    /// The mode-0x26 camera's activate hook <c>FUN_1406e52f0</c> ends with
    ///
    /// <code>
    ///   cVar1  = *(char *)((longlong)param_1 + 0x185);   // enabled_flag, stored by the apply
    ///   plVar5 = FUN_14071f4b0(*(longlong *)(DAT_142b06af8 + 0x38860));   // the local player
    ///   FUN_1405343b0(plVar5, cVar1, 3);
    /// </code>
    ///
    /// and the deactivate hook <c>FUN_1406e5440</c> calls <c>FUN_1405343b0(player, 0, 3)</c> —
    /// a symmetric set/clear. <c>FUN_1405343b0(obj, value, bit)</c> sets that bit in a hide mask
    /// at obj+0x8d7 when value is non-zero and clears it when it is zero, keeps a summary bit at
    /// obj+0x8ce, and finishes with <c>FUN_14047e170(node, ~summary &amp; 1)</c>, which toggles
    /// scene-node visibility. ANY hide bit set means visibility 0.
    ///
    /// This is the answer to the C server's "the camera moves per screen and the character is
    /// visible in NONE of the nine shots". It sent 1 every time. Its single run with 0
    /// (2026-08-04 22:32) was black for the unrelated reason that the FOV was 0, and was
    /// therefore scored "enabled_flag is not the lever" on void evidence.
    /// </summary>
    private const byte ShowSubject = 0;

    /// <summary>
    /// The client's own default, from the mode-0x26 constructor: <c>param_1[0x2c] = 0x425c0000</c>
    /// is 55.0f at camera+0x160, precisely the slot the apply writes <c>unk_f32_3</c> into.
    /// </summary>
    private const float DefaultFov = 55f;

    /// <summary>
    /// Pin the character to the shot's mark on every request.
    ///
    /// The stock menu character stands on one spot per screen; ours can be walked away from it,
    /// and once it has been, every framing here is aimed at empty ground. The reference footage
    /// settles that the server owns this: the RIDES tarmac is composed and EMPTY for a frame
    /// before the vehicle appears in it, so the subject is placed into a shot that already exists.
    ///
    /// <b><c>trigger_loading_screen</c> is FALSE and that is the whole point.</b> The C server's
    /// one teleport attempt used TRUE, which froze the character ~14 s behind a loading screen,
    /// and the two halves were never separated. Off this switch if the menu starts stuttering.
    ///
    /// <para>
    /// <b>2026-08-21 (round 21 camera-re) — THE LAW BELOW IS WRONG AND IS RETRACTED.</b>
    /// findings entry 27 read "<i>any</i> <c>ClientUpdate.UpdateLocation</c> processed while the
    /// menu is up permanently kicks the camera out of mode 0x26". The client's own reader
    /// (<c>FUN_140404f20 case 10</c>) contains no camera-mode change at all: it moves the player
    /// and calls the CURRENT camera's "my target moved" hook (<c>FUN_14047e540</c>, flag bit
    /// 0x40 + vtable +0xc0). And every reply re-enters mode 0x26 first
    /// (<c>FUN_140aa4020</c> calls <c>FUN_140469580(game, 0x26)</c> before the apply), so
    /// nothing about it could be permanent. The reference server sends a mark with EVERY
    /// StaticView reply. What DID break the 2026-08-12 runs is the THIRD trailer byte,
    /// <c>trigger_loading_screen</c> — h1emu's schema defaults it to <b>true</b>, and it sets
    /// the game flag at +0x38ef1 that drives the loading screen. See
    /// <c>docs/ghidra-knowledge\05-staticview-camera.md</c> §5-§6.
    /// </para>
    /// <para>
    /// This switch nevertheless stays OFF in this wave: the reference's own verbatim marks are
    /// what ship (see <see cref="ReferenceShots"/>), and re-deriving marks is a separate change
    /// that wants its own click.
    /// </para>
    /// <para>
    /// The TS server ships with <c>PIN_SUBJECT_TO_MARK = false</c> for the same reason, and gates
    /// h1emu's two menu-time UpdateLocation senders behind <c>[STATICVIEW-GUARD]</c> for 1087
    /// pre-transfer. LAW 4: it stays false.
    /// </para>
    /// <para>
    /// Timeline tell: the comment at <see cref="SubjectMark"/> records the sub-id being corrected
    /// from big-endian <c>00 0a</c> to little-endian <c>0a 00</c> — i.e. this packet was never
    /// actually dispatched before that fix, and the known-good in-world runs (2026-08-03 →
    /// 08-05) all predate the pin ever reaching the client. The 2026-08-12 baseline log then
    /// shows every StaticView reply tagged <c>+mark</c>: it fired on every screen of the run that
    /// stalled.
    /// </para>
    /// <para>
    /// The problem this switch was written to solve (a walked-away character framed against empty
    /// ground) is real but must be solved without UpdateLocation — the menu character wants to be
    /// a separate decorative entity, which is exactly what <see cref="ZoneMannequin"/> is.
    /// </para>
    /// </summary>
    private const bool PinSubjectToMark = false;

    /// <summary>
    /// The FIRST trailer byte of <c>11 0a 00</c>, and the one that decides whether the packet
    /// does anything at all. <c>FUN_140404f20 case 10</c> gates the whole teleport block on it:
    /// with <c>00</c> the client parses the position and then discards it. This writer shipped
    /// <c>00</c>, so every mark it ever sent was a no-op — which is a second, independent reason
    /// the 2026-08-12 "pin the subject" experiments produced no visible movement. The reference
    /// server writes <c>01</c>. Kept as a named constant because flipping it is the difference
    /// between a mark that moves the menu character and one that does not.
    /// </summary>
    private const bool MarkAppliesPosition = true;

    // ---------------------------------------------------------------------------------------
    // Marks. Every coordinate below is read out of LoginZone.zone, not eyeballed.
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// The lobby mark — <see cref="ZoneSendSelf"/>'s spawn, and the only spot in this file whose
    /// ground clearance is measured (ground y ~506.2, 289 prop instances within 60 m). Identical
    /// to the TS server's LOBBY_X/Y/Z, checked value for value.
    /// </summary>
    private const float LobbyX = ZoneSendSelf.SpawnX;
    private const float LobbyY = ZoneSendSelf.SpawnY;
    private const float LobbyZ = ZoneSendSelf.SpawnZ;

    /// <summary>
    /// Bearing from the lobby mark to the helipad, <c>atan2(dx, dz)</c>:
    /// <c>lobby + dir(2.16966) * 20.4</c> lands on
    /// <c>Vehicle_Common_Helicopter01_Grounded01</c> at (-15.38, 506.41, 268.69), the only
    /// instance in the zone.
    /// </summary>
    private const float HelipadBearing = 2.16966f;

    /// <summary>The helicopter itself, and which way it points — the SUBJECT of the PLAY shot.
    /// Same instance record the bearing above was solved from.</summary>
    private const float HeliX = -15.38f;
    private const float HeliY = 506.41f;
    private const float HeliZ = 268.69f;
    private const float HeliHeading = -2.094f;

    /// <summary>
    /// How far round from "camera directly opposite the helipad" the main-menu camera sits.
    ///
    /// <b>This one number is fixed by the reference footage twice over, which is why it is a
    /// constant and not a taste.</b> Swinging the camera by this much:
    ///
    /// <list type="bullet">
    /// <item>puts the helicopter about 24 degrees to the character's left —
    ///   <c>atan2(-20.4 sin a, 4 + 20.4 cos a)</c> for a = 0.5 — which is where it sits in the
    ///   reference frame relative to the character;</item>
    /// <item>and leaves the view axis within 3 degrees of perpendicular to the helicopter's own
    ///   rotation (-2.094), so the aircraft is seen BROADSIDE — which is exactly how it is
    ///   framed there.</item>
    /// </list>
    ///
    /// Two independent facts about the reference shot, one parameter, no slack. A value chosen
    /// to satisfy the angle alone would not have made it broadside as well.
    /// </summary>
    private const float MainMenuCameraSwing = 0.50f;

    /// <summary>
    /// The maintenance yard — <c>Common_Props_SemiVolvo_Body</c> at (22.29, 505.85, 282.39),
    /// rotation -0.631, with <c>Common_Props_AbandonedSedan</c> 4.9 m behind it.
    ///
    /// This is the backdrop of the CHARACTER and APPEARANCE screens in the reference footage: a
    /// dark red Volvo tractor filling the middle of frame, grille toward camera, with a green
    /// car showing past its left. The identification is checked, not assumed — from a camera in
    /// front of the grille the sedan bears 2.4496 against a view bearing of 2.5106, i.e. just to
    /// the left, which is where it appears.
    /// </summary>
    private const float TruckX = 22.29f;
    private const float TruckZ = 282.39f;

    /// <summary>
    /// Ground at the yard. The truck, sedan and hesco instances there sit at y 505.83-505.94, so
    /// 506.0 is the same fingertip of clearance the lobby mark has. NOT measured off the client
    /// the way the lobby and Z2 spawns were — if the character sinks or drops here, measure it
    /// from the position stream rather than nudging.
    /// </summary>
    private const float YardY = 506.0f;

    // ---------------------------------------------------------------------------------------
    // THE MANNEQUIN MARK. Imported from the TS server (classes/staticview.ts MANNEQUIN_*), which
    // derives rather than bakes it, so the derivation comes across too.
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// Bearing from the truck to the lobby, and its reverse.
    ///
    /// <para>
    /// The mannequin mark sits on the FAR side of the truck from the lobby, so that from a camera
    /// even further out on that same axis the truck fills the backdrop AND bodily occludes the
    /// real character standing 60 m beyond at the lobby spawn. The near-collinearity is also what
    /// keeps <see cref="ComputeAimOffsets"/> tiny: the client's aim baseline points at the real
    /// player, and the real player is almost exactly behind the mannequin.
    /// </para>
    /// </summary>
    private static readonly float TruckToLobbyBearing =
        MathF.Atan2(LobbyX - TruckX, LobbyZ - TruckZ);

    private static readonly float MannequinSideBearing = TruckToLobbyBearing + MathF.PI;

    /// <summary>Where the ghost stands: 5 m out from the truck's origin along
    /// <see cref="MannequinSideBearing"/>. Works out to (27.286, 506.000, 282.590), the same
    /// three numbers the TS server logs at startup.</summary>
    internal static readonly float MannequinX = TruckX + (MathF.Sin(MannequinSideBearing) * 5.0f);

    internal static readonly float MannequinY = YardY;

    internal static readonly float MannequinZ = TruckZ + (MathF.Cos(MannequinSideBearing) * 5.0f);

    /// <summary>
    /// Which way the ghost faces to look INTO the camera, which sits further out along the same
    /// bearing. 1.5309 rad. LAW 3 lives on the other end of this number: the mannequin's
    /// orientation is DERIVED from it and nothing else, never copied off a live positionUpdate.
    /// </summary>
    internal static readonly float MannequinHeading = MannequinSideBearing;

    /// <summary>Turned away — the <c>kotkappearancegearback</c> pose. 4.6725 rad. The CAMERA
    /// never moves for this screen; the mannequin does. A camera flip would put the real player
    /// behind the eye and swing the aim offset by ~pi.</summary>
    internal static readonly float MannequinHeadingBack = MannequinHeading + MathF.PI;

    /// <summary>
    /// Master switch for anchoring the character screens on the yard ghost rather than on the
    /// real, un-moveable lobby character. False falls back to <see cref="Viewpoints"/>, which is
    /// this file's own lobby-anchored calibration and is kept working for exactly that purpose.
    ///
    /// <para>
    /// <b>ROUND 21: FALSE.</b> The reference server sends <b>zero</b> <c>0xd6</c>
    /// AddLightweightPc in the whole menu zone — it has no mannequin at all
    /// (<c>menu_visual_parity.md</c> §4). Its menu character IS the real
    /// <c>SendSelfToClient</c> player, moved between screens by <c>11 0a 00</c> UpdateLocation.
    /// Turning this off is one of the two changes that make our gear screens stop looking
    /// nothing like the reference's; the other is <see cref="ReferenceViewpointsOnly"/>. Flip both back to
    /// restore the round-16..20 menu exactly.
    /// </para>
    ///
    /// <para>
    /// It wants flipping together with <c>ZoneMannequin.Enabled</c>, which is the real master
    /// switch for the ghost's existence — this one only decides whether
    /// <see cref="MannequinViewpoints"/> is consulted.
    /// </para>
    /// </summary>
    internal const bool UseYardMannequin = false;

    // ---------------------------------------------------------------------------------------
    // ROUND 21 — THE REFERENCE CAMERAS, VERBATIM
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Answer only the two viewpoints the reference answers, with the reference's bytes, and reply to
    /// nothing else.</b>
    ///
    /// <para>
    /// From <c>research/zonedecode_menu\timeline_all.txt</c>, byte-identical across all
    /// four captured menu sessions. The client asked for <c>kotkdefault</c>,
    /// <c>kotkgamemodes</c>, <c>kotkcrates</c>, <c>kotkcharacter</c> (x2),
    /// <c>kotkappearance</c> (x2), <c>kotkappearancegear</c>, <c>kotkappearancegearback</c>,
    /// <c>kotkappearancegearchest</c> — 13 requests in the long browse session — and the
    /// reference answered <b>one</b>. Every other screen simply inherits whatever camera was
    /// last set, which the client's own request sender (<c>FUN_140aa4530</c>, which only stores
    /// the name and posts) makes safe.
    /// </para>
    ///
    /// <para>
    /// <b>Why the bytes are pasted and not computed.</b> the reference's <c>distance</c> and <c>pitch</c> are
    /// both <b>0</b> on both viewpoints. With <c>eye = target + distance·dir</c> that makes the reference's
    /// <c>target</c> the camera EYE, placed absolutely and aimed by <c>yaw_base</c> plus the
    /// <c>aim_side</c>/<c>aim_up</c> pair. This file ORBITS: a subject anchor plus pivotHeight
    /// plus pitch plus distance, inverted into an eye by geometry. The two models do not convert
    /// into each other under our reading of the yaw sign — <c>menu_visual_parity.md</c> §2.3
    /// works the arithmetic and finds the reference's <c>kotkdefault</c> yaw pointing AWAY from the reference's own
    /// subject mark under our <c>atan2(dx, dz)</c> convention. That mismatch is a live hypothesis
    /// for why our re-derived cameras looked wrong on screen, and it is precisely why re-deriving
    /// is banned here. The 52-byte reply shape our <see cref="Reply"/> writer produces is
    /// independently validated by the reference wire, so this is a table swap, not a rewrite.
    /// </para>
    ///
    /// <para>
    /// False restores the ~24-viewpoint per-screen tables (<see cref="Viewpoints"/> +
    /// <see cref="MannequinViewpoints"/>) and this file's own calibration.
    /// </para>
    /// </summary>
    internal const bool ReferenceViewpointsOnly = true;

    /// <summary>
    /// <c>kotkdefault</c> — the main menu backdrop. <c>ea 02 00</c>, 52 B, t 20.716.
    ///
    /// <para>
    /// Decodes as: state 0, target (-33.5, 507.80, 280.27), yaw_base -1.5, yaw_offset 0,
    /// pitch <b>0</b>, distance <b>0</b>, aim_side 0.499, aim_up 0.488, fov 55.0, unk_dword 0,
    /// enabled_flag 0. Ours computed target (-32.26, 507.71, 280.21) — within 1.24 m, so our
    /// anchor was essentially right — but yaw_base -0.4719 (59° out) and distance 1.8.
    /// </para>
    /// </summary>
    private static readonly byte[] KotkDefaultReply = Convert.FromHexString(
        "ea020000000000000006c266e6fd438f228c430000c0bf000000000000000000000000ee7cff3e23dbf93e"
            + "00005c420000000000");

    /// <summary>
    /// <c>kotkgamemodes</c> — the PLAY / queue screen. <c>ea 02 00</c>, 52 B, t 22.043.
    ///
    /// <para>
    /// Decodes as: state 0, target (-25.0, 515.70, 263.50), yaw_base -1.4, yaw_offset 0,
    /// pitch <b>0</b>, distance <b>0</b>, aim_side 0.410, aim_up -0.615, fov <b>59.0</b>,
    /// unk_dword 0, enabled_flag 0. Ours routed this to <c>Overhead()</c> — helipad bearing
    /// 2.16966, pitch pi/4, distance 9.5, fov 55 — a completely different shot.
    /// </para>
    /// <para>
    /// The camera looking AWAY from the marked character here is correct and expected: the retail
    /// queue screen has no character in it (<c>research/reference_stills\menu_spec\</c>).
    /// the reference's eye sits ~9 m up looking down at fov 59 and the mark is 47 m away and 9.7 m below.
    /// Our design intent for this screen was right; only the numbers were wrong.
    /// </para>
    /// </summary>
    private static readonly byte[] KotkGameModesReply = Convert.FromHexString(
        "ea0200000000000000c8c1cdec004400c083433333b3bf00000000000000000000000085ebd13ea4701dbf"
            + "00006c420000000000");

    /// <summary>
    /// The <c>kotkdefault</c> subject mark. <c>11 0a 00</c>, 38 B, same flush as the reply.
    /// Position (-31.53, 506.42, 279.72) w=1.0, rotation identity, trailer <c>01 00 00</c>.
    ///
    /// <para>
    /// <b>The trailer, settled 2026-08-21 from the client's reader</b> (<c>FUN_140404f20</c>
    /// <c>case 10:</c>): <c>01 00 00</c> = <c>apply_position = 1</c>, <c>unk_u8_1 = 0</c>,
    /// <c>trigger_loading_screen = 0</c>. The label was on the wrong byte — the first byte is the
    /// gate on the whole teleport block, and this file's writer used to send <c>00</c> there,
    /// which made every mark it produced a no-op. the reference's menu shows no loading screen because the
    /// THIRD byte is 0. See <see cref="MarkAppliesPosition"/> and
    /// <c>docs/ghidra-knowledge\05-staticview-camera.md</c> §5.
    /// </para>
    /// </summary>
    private static readonly byte[] KotkDefaultMark = Convert.FromHexString(
        "110a00713dfcc1c335fd4329fc8b430000803f0000000000000000000000000000803f010000");

    /// <summary>
    /// The <c>kotkgamemodes</c> subject mark. <c>11 0a 00</c>, 38 B.
    /// Position <b>(18.71, 505.96, 280.70)</b> w=1.0, rotation identity, trailer <c>01 00 00</c>.
    ///
    /// <para>
    /// <b>the reference's PLAY screen MOVES the character</b> — 50 m across the map, right next to the
    /// maintenance-yard truck this file's own <c>TruckX = 22.29</c> / <c>TruckZ = 282.39</c>
    /// describes. We moved nobody: <c>Overhead()</c> carries <c>PinsSubject: false</c>, so no
    /// mark was ever sent for this screen at all.
    /// </para>
    /// </summary>
    private static readonly byte[] KotkGameModesMark = Convert.FromHexString(
        "110a0014ae9541e1fafc439a598c430000803f0000000000000000000000000000803f010000");

    /// <summary>The two viewpoints the reference answers, and their packets in the reference's send order:
    /// the <c>ea 02 00</c> reply first, then the <c>11 0a 00</c> mark, in the same flush.</summary>
    private static readonly Dictionary<string, (byte[] Reply, byte[] Mark)> ReferenceShots =
        new(StringComparer.Ordinal)
        {
            ["kotkdefault"] = (KotkDefaultReply, KotkDefaultMark),
            ["kotkgamemodes"] = (KotkGameModesReply, KotkGameModesMark),
        };

    /// <summary>
    /// Non-const mirror of <see cref="ReferenceViewpointsOnly"/>. The switch itself stays a
    /// <c>const bool</c> because that is what law 10 asks for and what the rest of this server
    /// greps as, but a const condition is folded at compile time and would make the fall-through
    /// provably unreachable — a CS0162 in a build kept at zero warnings.
    /// </summary>
    private static readonly bool UseReferenceCameras = ReferenceViewpointsOnly;

    /// <summary>Viewpoint names already logged as unanswered, so a browsing session prints each
    /// one once instead of once per screen switch.</summary>
    private static readonly HashSet<string> UnansweredLogged = new(StringComparer.Ordinal);

    // ---------------------------------------------------------------------------------------
    // Framing calibration, imported wholesale from the TS server's round-16 state.
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// How many radians of <c>aimSide</c> put the subject at <c>frameX</c> — its centre as a
    /// fraction of frame width, 0 = left edge, 0.5 = centred, 1 = right edge.
    ///
    /// <para>
    /// SIGN, from two independent measurements that agree: the 2026-08-12 shotqueue sweep found
    /// a POSITIVE aimSide yaws the aim LEFT so the subject slides RIGHT (-0.5 pushed it out the
    /// left edge), and session 121518 found a +0.15 trim left every gear close-up sitting ~13%
    /// RIGHT of centre. So a subject wanted LEFT of centre needs a NEGATIVE offset, and the
    /// formula is <c>(frameX - 0.5) * fov</c>.
    /// </para>
    /// <para>
    /// GAIN = 2.0, SETTLED by frame measurement in session 131151 and not to be re-tuned. Round
    /// 12c shipped 1.0 (the small-angle formula) while writing down the exact falsifying test:
    /// "if the next click-test shows these shots landing HALFWAY to their target frame position,
    /// raise the gain to 2.0". The session showed exactly that, on every offset-bearing shot at
    /// once and on none of the frameX=0.50 controls:
    /// <list type="bullet">
    /// <item>full-body roots (frameX 0.74) landed at 62-64% X against a 74% target — halfway from
    ///   the 50% a zero offset gives;</item>
    /// <item>gear close-ups (frameX 0.27) landed at 37-39% X against 27% — again halfway;</item>
    /// <item>the frameX=0.50 shots landed at 50%, which rules out a general aim-scaling error.</item>
    /// </list>
    /// So the fov field is a HALF-angle for this purpose and the gain is 2. The per-shot frameX
    /// values are retail MEASUREMENTS; this one constant is the calibration.
    /// </para>
    /// </summary>
    private const float FrameOffsetGain = 2.0f;

    private static float AimSideForFrameX(float frameX, float fov) =>
        (frameX - 0.5f) * fov * (MathF.PI / 180f) * FrameOffsetGain;

    /// <summary>
    /// 2026-08-15 (round 12c, session 121518): the close-up VERTICAL trim is now ZERO.
    ///
    /// It was -0.08 rad, added on top of an aim already 0.05-0.06 m below the eye, to compensate
    /// for close-ups "landing high" — but the frame analysis showed head/face/eyes riding 21-29%
    /// too high and the legs shot 12% too LOW, i.e. a PER-SLOT error rather than a constant one.
    /// That is fixed at the source now (each close-up aims level with its own eye height — see
    /// the per-slot aim heights in <see cref="MannequinViewpoints"/>), so the constant trim has
    /// nothing left to compensate for. Kept as a named zero rather than deleted: it is the one
    /// lever to re-open if a click-test shows every close-up off vertically by the SAME amount.
    /// </summary>
    private const float MannequinCloseupUpTrim = 0.0f;

    /// <summary>
    /// Radians of camera swing pushing the subject into the right third, clear of the menu
    /// column — the ORIGINAL, geometry-only off-centre mechanism.
    ///
    /// <para>
    /// It is still used by the lobby-anchored <see cref="Viewpoints"/> fallback and is
    /// deliberately NOT used by the mannequin table, which composes horizontally with
    /// <see cref="AimSideForFrameX"/> instead. Two mechanisms for one job looks redundant; it is
    /// not. This one moves the aim point and therefore the whole shot; that one moves only the
    /// aim direction, leaving the eye and hence the framing numbers (pivot, distance, lens)
    /// independent of where the subject sits across the frame. Retail's per-screen frameX values
    /// are only transferable under the second.
    /// </para>
    /// </summary>
    private const float FrameOffCentre = 0.42f;

    /// <summary>
    /// The distance every FULL-BODY mannequin root shot uses. 2026-08-15 (round 14, session
    /// 131151): was 3.2, which framed the body at 58% of frame height against retail's 73%. The
    /// measurement is on the CHARACTER root frame (grid/g_c_0148.png): head 235 px -> feet 785 px
    /// of a 941 px frame, so 3.2 * 58/73 = 2.56 -> 2.6. The aim stays 1.0 above the base;
    /// scaling about that point lands the head at ~16% and the feet at ~88%, the retail spec
    /// exactly.
    /// </summary>
    private const float RootFullBodyDistance = 2.6f;

    /// <summary>
    /// The WEAPONS screens are a chest-height crop, not a full-body shot — retail runs the legs
    /// off the bottom edge so the held gun fills the left third. At fov 55 the frame covers
    /// 2 * 1.7 * tan(27.5°) = 1.77 m, so aiming at 1.20 spans 0.315-2.085 m of the subject,
    /// putting a 1.8 m head at 16.1% and the bottom edge at mid-shin. Both match
    /// <c>reference_stills/menu_spec/retail_WEAPONS_wg_t1.png</c>.
    /// </summary>
    private const float WeaponsDistance = 1.7f;

    /// <summary>
    /// Where the gear close-ups put their subject across the frame. 2026-08-15 (round 17,
    /// session 153101): raised 0.27 -> 0.33.
    ///
    /// <para>
    /// Round 12c put every close-up at retail's left third (0.27) on the grounds that the skin
    /// grid owns x 45-90%. It does — but the panel on the OTHER side was never measured, and at
    /// these narrow lenses the subject is wide enough in frame to reach it: the torn-paper panel
    /// owns x 0-12% and the "APPEARANCE / GEAR" title block reaches x 23%. Measured landing
    /// centres were 20-22% X against the 27% requested — ~5-6 points left of target, the residual
    /// the gain calibration does not cover at fov 32-45. Raising the request by the same amount
    /// moves the render to ~26-27% and the subject's left edge to ~17-18%, clear of both, while
    /// the right edge (~36%) stays well clear of the grid. The aim offsets SHRINK with it (chest
    /// at fov 45: -0.361 -> -0.267 rad), so this moves away from the calibration limit.
    /// </para>
    /// <para>
    /// The fov-55 WEAPONS screens keep 0.27 — at that lens the whole subject and the held rifle
    /// are clear of the panel, and their framing is measured off a retail still.
    /// </para>
    /// </summary>
    private const float CloseupFrameX = 0.33f;

    /// <summary>
    /// Fuselage mid-height above the helipad, in metres — the aim point of the PLAY shot
    /// (absolute Y 507.91).
    ///
    /// <para>
    /// 2026-08-15 (round 16, session 142001): the shot had been aiming at 3.0, the top of the
    /// ROTOR MAST, which is exactly what filled the frame — a near-vertical plan view of the
    /// rotor disc. Retail reads side-on-from-above: the fuselage spans x 48-84%, the mast top
    /// sits at y≈14%, the nose runs toward y 78-92%. The subject of the retail shot is the
    /// AIRFRAME, so the aim drops to the fuselage.
    /// </para>
    /// </summary>
    private const float HeliFuselageHeight = 1.5f;

    /// <summary>
    /// PLAY / queue-screen overhead geometry. 45° at 9.5 m, and both halves are constrained.
    ///
    /// <para>
    /// PITCH: measuring retail directly, the airframe runs mast (y 14%) to nose (y ~85%), i.e.
    /// 71-78% of frame height for a ~12 m aircraft. A horizontal 12 m airframe projects
    /// 12*sin(pitch), and the frame height at the subject is 2*d*tan(fov/2) = 9.89 m at d=9.5 —
    /// so 55° gives 99% (over-full, the plan view being fixed) and 45° gives 86%, the retail band.
    /// </para>
    /// <para>
    /// DISTANCE: 9.5 is the LARGEST the player-out-of-frame margin allows at this pitch. The
    /// margin is a perspective effect and shrinks as the camera pulls back:
    /// <c>margin(P, d) = P - atan((1.5 + d sin P) / (20.4 + d cos P))</c>, which must exceed the
    /// frame's 27.5° vertical half-angle. 45°/9.5 gives 28.1°, i.e. 0.014 frame-heights clear —
    /// thin, and honestly so. At d=11.5 the airframe drops to 68% of frame height AND the margin
    /// goes negative.
    /// </para>
    /// <para>
    /// <b>NOT PORTED: the round-17 PLAY_HIDE_SUBJECT experiment.</b> The TS server currently runs
    /// with <c>hideSubject</c> true and takes the retail geometry (35°/11.5) that only becomes
    /// legal once the player no longer has to be framed out. That is an EXPERIMENT: whether the
    /// hide bit sticks across back-navigation is untested on 1087, and the failure mode is the
    /// character vanishing from the root menu afterwards. This server takes the proven,
    /// player-visible answer. If the TS experiment comes back clean, the change here is these two
    /// constants and <see cref="Shot.HideSubject"/> on the overhead shot.
    /// </para>
    /// <para>
    /// ALSO NOT DONE, deliberately: retail's nose points DOWN-SCREEN, which needs the camera
    /// swung toward the helicopter's own heading (116° from where the eye sits). The computed
    /// aimSide goes -0.42 rad at 40° of swing and -1.39 at 120°, against a proven ±0.5 range, and
    /// it gives up the "eye on the far side of the helipad" rule that keeps the player out of
    /// frame at all.
    /// </para>
    /// </summary>
    private static readonly float HeliOverheadPitch = MathF.PI / 4f;

    private const float HeliOverheadDistance = 9.5f;

    /// <summary>
    /// One menu screen, described the way a shot is composed rather than the way the packet is
    /// laid out. <see cref="Compose"/> turns it into the wire fields.
    /// </summary>
    /// <param name="SubjectHeading">Which way the subject faces. For the character screens this
    /// equals <paramref name="CameraBearing"/>, which is what makes them face the camera.</param>
    /// <param name="PivotHeight">Height up the subject the EYE sits at — about 1.6 is the head on
    /// this actor model, 1.2 the chest, 0.3 the ankles.</param>
    /// <param name="CameraBearing">Absolute world bearing at which the EYE sits, measured from
    /// the subject, <c>atan2(dx, dz)</c>.</param>
    /// <param name="CameraPitch">Radians; positive lifts the eye above the pivot height.</param>
    /// <param name="OffCentre">Radians to swing the aim so the subject sits off the centre line.
    /// Positive puts the subject to the RIGHT of frame. The geometry-only mechanism; zero on
    /// every shot that uses <paramref name="FrameX"/> instead.</param>
    /// <param name="AimSide">unk_f32_1 — see <see cref="ComputeAimOffsets"/>.</param>
    /// <param name="AimUp">unk_f32_2 — same.</param>
    /// <param name="AimAuto">Compute the pair at request time from the composed eye, this shot's
    /// look-at point and the client's fixed baseline, instead of using the static values.</param>
    /// <param name="LookAtHeight">Height above the subject's base the auto-aim looks at. On every
    /// close-up this equals <paramref name="PivotHeight"/> — a LEVEL shot.</param>
    /// <param name="AimSideOffset">Extra aimSide added purely to COMPOSE: it slides the subject
    /// sideways in frame without moving the camera. Built by <see cref="AimSideForFrameX"/>.</param>
    /// <param name="FrameX">The retail frame position <paramref name="AimSideOffset"/> was built
    /// from, carried so the log line can print it.</param>
    /// <param name="HideSubject">Reply enabled_flag: hides the LOCAL player. Dormant.</param>
    /// <param name="IsMannequin">This shot frames the yard ghost, which therefore has to exist
    /// before the camera cut arrives.</param>
    private readonly record struct Shot(
        float SubjectX,
        float SubjectY,
        float SubjectZ,
        float SubjectHeading,
        float PivotHeight,
        float CameraBearing,
        float CameraPitch,
        float Distance,
        float OffCentre,
        float Fov,
        bool PinsSubject,
        float AimSide = 0f,
        float AimUp = 0f,
        bool AimAuto = false,
        float LookAtHeight = 0f,
        float AimSideOffset = 0f,
        float FrameX = 0.5f,
        bool HideSubject = false,
        bool IsMannequin = false);

    /// <summary>
    /// The aimUp that RE-LEVELS the camera: the client's baseline aims at the subject's feet,
    /// i.e. down by <c>atan(eyeHeight/distance)</c>; this cancels that and then aims at
    /// <paramref name="aimHeight"/> instead. It is how retail frames a chest or a head rather
    /// than a pair of boots.
    /// </summary>
    private static float AimAt(float aimHeight, float eyeHeight, float distance) =>
        MathF.Atan(eyeHeight / distance) + MathF.Atan((aimHeight - eyeHeight) / distance);

    /// <summary>
    /// A character shot on the lobby mark, camera in front of their face. The camera bearing and
    /// the subject heading are the same value by construction — that is what "facing camera"
    /// means, and keeping it as one parameter makes it impossible to set them inconsistently.
    /// </summary>
    private static Shot Lobby(
        float pivotHeight, float pitch, float distance, float fov = DefaultFov, float aimUp = 0f)
    {
        // Opposite the helipad, then swung by MainMenuCameraSwing — see that constant.
        float bearing = HelipadBearing - MathF.PI + MainMenuCameraSwing;
        return new Shot(LobbyX, LobbyY, LobbyZ, bearing, pivotHeight, bearing, pitch, distance,
            FrameOffCentre, fov, PinsSubject: true, AimUp: aimUp);
    }

    /// <summary>
    /// A character close-up on the lobby mark.
    ///
    /// <para>
    /// HISTORY, and the reason the name no longer matches what it does: this used to place the
    /// subject in the maintenance yard, which is the reference footage's backdrop for these
    /// screens — but placing them there requires a menu-time teleport, and a menu-time teleport
    /// permanently breaks StaticView reply application (see <see cref="PinSubjectToMark"/>). So
    /// the subject is the character exactly where it already stands, and only the framing
    /// distinguishes the gear screens. The yard is reached instead by putting a SEPARATE entity
    /// there — <see cref="ZoneMannequin"/> — which is what <see cref="MannequinViewpoints"/> is
    /// for. This table remains the fallback when that is switched off.
    /// </para>
    /// </summary>
    private static Shot Yard(
        float pivotHeight, float pitch, float distance, float aimUp = 0f,
        float fov = DefaultFov, float offCentre = FrameOffCentre)
    {
        float bearing = HelipadBearing - MathF.PI + MainMenuCameraSwing;
        return new Shot(LobbyX, LobbyY, LobbyZ, bearing, pivotHeight, bearing, pitch, distance,
            offCentre, fov, PinsSubject: false, AimUp: aimUp);
    }

    /// <summary>
    /// A character shot anchored on the YARD MANNEQUIN instead of the lobby-pinned real
    /// character. The aim is COMPUTED (<see cref="Shot.AimAuto"/>) because the client's baseline
    /// aims at the real player 60 m behind the truck on the same axis — near-collinear, so the
    /// offsets stay tiny by construction rather than by luck.
    /// </summary>
    /// <param name="aimHeight">Height up the mannequin the camera looks at. On every close-up it
    /// equals <paramref name="pivotHeight"/>, i.e. a level shot.</param>
    /// <param name="frameX">Where the retail screen puts the subject's centre across the frame
    /// width. It composes without moving the camera, so the framing numbers stay independent.</param>
    private static Shot MannequinYard(
        float pivotHeight, float pitch, float distance, float aimHeight,
        float fov = DefaultFov, float frameX = 0.5f) =>
        new(MannequinX, MannequinY, MannequinZ, MannequinHeading, pivotHeight,
            MannequinSideBearing, pitch, distance, OffCentre: 0f, fov, PinsSubject: false,
            AimAuto: true, LookAtHeight: aimHeight,
            AimSideOffset: AimSideForFrameX(frameX, fov), FrameX: frameX, IsMannequin: true);

    /// <summary>
    /// The bird's-eye PLAY / queue shot: the grounded helicopter from above, tarmac filling the
    /// frame, no character in it. The eye sits on the FAR side of the helipad from the lobby
    /// (<see cref="HelipadBearing"/> continued), which is what makes the baseline aim direction
    /// to the player share the look-down yaw exactly — the horizontal component of the
    /// player-exclusion margin is then 0.000 by construction and cannot drift.
    /// </summary>
    private static Shot Overhead() =>
        new(HeliX, HeliY, HeliZ, HeliHeading, HeliFuselageHeight, HelipadBearing,
            HeliOverheadPitch, HeliOverheadDistance, OffCentre: 0f, DefaultFov,
            PinsSubject: false, AimAuto: true, LookAtHeight: HeliFuselageHeight,
            // Retail's fuselage spans x 48-84%, so the aircraft sits right of centre. A pure aim
            // offset: the camera does not move, so the player margin is unaffected.
            AimSideOffset: AimSideForFrameX(0.66f, DefaultFov), FrameX: 0.66f);

    /// <summary>
    /// The viewpoint names the client asks for. **This list is open, not closed** — the C server
    /// logged eleven, then found <c>kotkappearancegeareyes</c> and
    /// <c>kotkappearancegearbodyarmor</c> in a later session. Anything not here is logged by name
    /// and left unanswered, which inherits the previous shot rather than breaking.
    ///
    /// Deliberately absent:
    /// <list type="bullet">
    /// <item><c>kotksettings</c> — frames no subject; a settings panel over the previous shot is
    ///   what the stock menu does.</item>
    /// <item>RIDES — its shot has a VEHICLE as the subject and no character at all, and this
    ///   server spawns no vehicles in the menu. An empty tarmac is worse than inheriting the gear
    ///   shot, so it stays unanswered until there is something to put in it.</item>
    /// </list>
    ///
    /// <para>
    /// This is the LOBBY-ANCHORED table and, since the mannequin landed, the FALLBACK — it is
    /// what answers when <see cref="UseYardMannequin"/> is false. Its numbers are the TS server's
    /// VIEWPOINTS, which that server likewise keeps untouched as its own fallback, so the two
    /// tables can be compared line for line.
    /// </para>
    /// </summary>
    private static readonly Dictionary<string, Shot> Viewpoints = new(StringComparer.Ordinal)
    {
        // PLAY / main menu, and the game-mode list behind it. Calibrated against the retail
        // screenshot (121.png): knees-up framing, camera ~chest height and ~1.8 m out, the aim
        // landing at the chest, subject near-centred, helicopter broadside behind-right.
        ["kotkdefault"] = Lobby(1.3f, 0.0f, 1.8f, DefaultFov, AimAt(1.25f, 1.3f, 1.8f)),
        ["kotkgamemodes"] = Lobby(1.3f, 0.0f, 1.8f, DefaultFov, AimAt(1.25f, 1.3f, 1.8f)),
        ["kotkbrduos"] = Lobby(1.3f, 0.0f, 1.8f, DefaultFov, AimAt(1.25f, 1.3f, 1.8f)),

        // CHARACTER and APPEARANCE roots — full body, head to feet.
        ["kotkcharacter"] = Yard(1.2f, 0.0f, 3.2f, AimAt(1.0f, 1.2f, 3.2f)),
        ["kotkappearance"] = Yard(1.2f, 0.0f, 3.2f, AimAt(1.0f, 1.2f, 3.2f)),
        ["kotkappearancegear"] = Yard(1.2f, 0.0f, 3.2f, AimAt(1.0f, 1.2f, 3.2f)),

        // Gear close-ups — eye at the slot's height, aim re-levelled onto the slot.
        ["kotkappearancegearhead"] = Yard(1.62f, 0.0f, 1.3f, AimAt(1.55f, 1.62f, 1.3f), 38f),
        ["kotkappearancegeareyes"] = Yard(1.66f, 0.0f, 0.95f, AimAt(1.6f, 1.66f, 0.95f), 32f),
        ["kotkappearancegearface"] = Yard(1.64f, 0.0f, 1.05f, AimAt(1.58f, 1.64f, 1.05f), 34f),
        ["kotkappearancegearchest"] = Yard(1.25f, 0.0f, 2.0f, AimAt(1.2f, 1.25f, 2.0f), 45f),
        ["kotkappearancegearbodyarmor"] = Yard(1.25f, 0.0f, 2.0f, AimAt(1.2f, 1.25f, 2.0f), 45f),

        // Feet: the client's aim-at-feet baseline IS the shot — a tiny lift so the boots sit just
        // below centre rather than dead on it.
        ["kotkappearancegearfeet"] = Yard(0.5f, 0.15f, 1.9f, 0.1f, 45f),
        ["kotkappearancegearlegs"] = Yard(0.75f, 0.0f, 2.1f, AimAt(0.6f, 0.75f, 2.1f), 45f),
        ["kotkappearancegearhands"] = Yard(1.05f, 0.0f, 1.6f, AimAt(1.0f, 1.05f, 1.6f), 42f),

        // Weapons are held out in front — body shot pulled back; the ATV needs room.
        ["kotkappearanceweapons"] = Yard(1.2f, 0.0f, 3.2f, AimAt(1.0f, 1.2f, 3.2f)),
        ["kotkappearanceweaponsguns"] = Yard(1.2f, 0.0f, 3.2f, AimAt(1.0f, 1.2f, 3.2f)),
        ["kotkappearanceweaponsmelee"] = Yard(1.2f, 0.0f, 3.2f, AimAt(1.0f, 1.2f, 3.2f)),
        ["kotkappearancevehiclesatv"] = Yard(1.0f, 0.05f, 6.0f, AimAt(0.8f, 1.0f, 6.0f), 50f),

        // Emotes are full-body animation — the widest of the character shots.
        ["kotkappearanceemotes"] = Yard(1.0f, 0.0f, 3.6f, AimAt(0.9f, 1.0f, 3.6f)),

        // Screens that frame the character without editing them.
        ["kotkcrates"] = Yard(1.2f, 0.0f, 3.2f, AimAt(1.0f, 1.2f, 3.2f)),
        ["kotkstats"] = Yard(1.2f, 0.0f, 3.2f, AimAt(1.0f, 1.2f, 3.2f)),
        ["kotkgrinder"] = Yard(1.2f, 0.0f, 3.2f, AimAt(1.0f, 1.2f, 3.2f)),
    };

    /// <summary>
    /// The MANNEQUIN-anchored variants of every character-framing screen, and what actually
    /// answers while <see cref="UseYardMannequin"/> is on.
    ///
    /// <para>
    /// The framing numbers started as 1:1 copies of the table above and have deliberately
    /// diverged: these are the ones calibrated against session 121518/131151/142001/153101 and
    /// the retail framing spec. Every per-shot value below carries its own derivation, because on
    /// this project a framing number without one is a number that gets re-tuned back to wrong.
    /// </para>
    /// <para>
    /// <c>kotkappearancegearback</c> keeps the FRONT camera — the MANNEQUIN turns instead. See
    /// <see cref="MannequinHeadingBack"/>.
    /// </para>
    /// </summary>
    private static readonly Dictionary<string, Shot> MannequinViewpoints =
        new(StringComparer.Ordinal)
        {
            // Full-body roots. Retail puts the subject RIGHT of centre (74% X) with the whole body
            // in frame, head at y≈15% and feet at y≈88% — which is exactly what aiming 1.0 above
            // the base gives for a 1.8 m body, so only the horizontal composition changes here.
            ["kotkcharacter"] =
                MannequinYard(1.2f, 0.0f, RootFullBodyDistance, 1.0f, DefaultFov, 0.74f),

            // APPEARANCE keeps its OWN d=2.4 and is NOT pulled to the root distance. Round 12c
            // derived 2.4 from the retail coverage description rather than a measurement, and
            // session 131151 vindicated it: on grid/g_c_0122.png the body runs head 205 px -> feet
            // ~900 px of 941 = 74% of frame height, already on the retail 73% target. It is the
            // shot the others were corrected TOWARD. Its residual defect is vertical, not scalar:
            // the feet sit at ~96% against retail's 88%, so if a later round wants it the aim
            // rises ~0.17 m (1.15 -> ~1.32) — NOT the distance.
            ["kotkappearance"] = MannequinYard(1.2f, 0.0f, 2.4f, 1.15f, DefaultFov, 0.74f),
            ["kotkappearancegear"] =
                MannequinYard(1.2f, 0.0f, RootFullBodyDistance, 1.0f, DefaultFov, 0.74f),

            // Gear close-ups. aimHeight == pivotHeight (a LEVEL shot, absolute look-at Y in the
            // comment), and the subject goes left of centre because the skin grid owns x 45-90%.
            // head/chest/legs/hands/face/eyes are the six the session-121518 frame analysis
            // measured; bodyarmor and back share the chest numbers.
            ["kotkappearancegearhead"] =
                MannequinYard(1.62f, 0.0f, 1.3f, 1.62f, 38f, CloseupFrameX),      // Y 507.62
            ["kotkappearancegeareyes"] =
                MannequinYard(1.66f, 0.0f, 0.95f, 1.66f, 32f, CloseupFrameX),     // Y 507.66
            ["kotkappearancegearface"] =
                MannequinYard(1.64f, 0.0f, 1.05f, 1.64f, 34f, CloseupFrameX),     // Y 507.64
            ["kotkappearancegearchest"] =
                MannequinYard(1.25f, 0.0f, 2.0f, 1.25f, 45f, CloseupFrameX),      // Y 507.25
            ["kotkappearancegearbodyarmor"] =
                MannequinYard(1.25f, 0.0f, 2.0f, 1.25f, 45f, CloseupFrameX),
            ["kotkappearancegearback"] =
                MannequinYard(1.25f, 0.02f, 2.2f, 1.25f, 45f, CloseupFrameX),

            // Feet, round 14 (session 131151): grid/g_c_0102.png put the boots at y 45-63% with a
            // dead 37% of bare tarmac under them. The lever is the AIM, and its sign is the
            // opposite of the intuitive one — raising the look-at point pushes everything BELOW it
            // further DOWN the frame, so the aim goes UP (0.15 -> 0.30) to drop the boots. With
            // the eye unmoved the aim tilts from 0.326 rad down to 0.252, which at fov 45 lands
            // the sole at y 67% and the boot top at y 61%: boots lower-centre, dead ground cut
            // from 37% to 33%. Distance and pitch are untouched on purpose — lowering the EYE was
            // checked and makes it worse, since a shallower camera pushes the frame's bottom edge
            // FURTHER out along the ground (0.90 m -> 1.21 m in front of the boots).
            ["kotkappearancegearfeet"] =
                MannequinYard(0.5f, 0.15f, 1.9f, 0.3f, 45f, CloseupFrameX),
            ["kotkappearancegearlegs"] =
                MannequinYard(0.75f, 0.0f, 2.1f, 0.75f, 45f, CloseupFrameX),      // Y 506.75

            // Hands: d 1.6 framed the HIPS with the hands out of shot. Eye and aim both drop to
            // hand height and the camera closes to 1.2 m so the hands fill the left third.
            ["kotkappearancegearhands"] =
                MannequinYard(1.05f, 0.0f, 1.2f, 1.05f, 42f, CloseupFrameX),      // Y 507.05

            // WEAPONS, round 14. These were 1:1 copies of the full-body root — dead-centre at
            // 3.2 m, which put the mannequin BEHIND the skin grid with empty hands. Both halves
            // are measured off reference_stills/menu_spec/retail_WEAPONS_wg_t1.png (1920x1080, the
            // screen at t=1 s, i.e. its DEFAULT state before the user browses):
            //   * frameX 0.50 -> 0.27. Retail's subject (ignoring the barrel) spans x 300-640 px,
            //     centre 470 = 24.5% — the left third, same reason as the close-ups. These keep
            //     0.27 rather than taking CloseupFrameX: at fov 55 the subject and the rifle are
            //     already clear of the left panel, and this framing is a retail measurement.
            //   * d 3.2 -> 1.7 and aim 1.0 -> 1.20, a LEVEL chest-height shot — see
            //     WeaponsDistance for the arithmetic that reproduces retail's crop exactly.
            ["kotkappearanceweapons"] =
                MannequinYard(1.2f, 0.0f, WeaponsDistance, 1.2f, DefaultFov, 0.27f),
            ["kotkappearanceweaponsguns"] =
                MannequinYard(1.2f, 0.0f, WeaponsDistance, 1.2f, DefaultFov, 0.27f),
            ["kotkappearanceweaponsmelee"] =
                MannequinYard(1.2f, 0.0f, WeaponsDistance, 1.2f, DefaultFov, 0.27f),

            ["kotkappearancevehiclesatv"] = MannequinYard(1.0f, 0.05f, 6.0f, 0.8f, 50f),

            // Emotes is the widest character shot by design, so it carries the same round-14
            // undersize defect as the other roots and takes the same 2.6/3.2 = 0.8125 correction
            // (3.6 -> 2.9) rather than a measurement of its own — no emote screen was ever
            // captured.
            ["kotkappearanceemotes"] = MannequinYard(1.0f, 0.0f, 2.9f, 0.9f),

            ["kotkcrates"] = MannequinYard(1.2f, 0.0f, RootFullBodyDistance, 1.0f),
            ["kotkstats"] = MannequinYard(1.2f, 0.0f, RootFullBodyDistance, 1.0f),
            ["kotkgrinder"] = MannequinYard(1.2f, 0.0f, RootFullBodyDistance, 1.0f),
        };

    /// <summary>
    /// The one shot that views the subject from behind rather than in front — the
    /// <see cref="UseYardMannequin"/>=false fallback for <c>kotkappearancegearback</c>. Built
    /// separately because <see cref="Yard"/>'s whole premise is that the camera is in front.
    /// </summary>
    private static Shot YardFromBehind()
    {
        Shot front = Yard(1.25f, 0.02f, 2.20f, AimAt(1.2f, 1.25f, 2.2f), 45f);
        return front with { CameraBearing = front.SubjectHeading + MathF.PI };
    }

    /// <summary>What a request resolved to, for the caller that has to make the subject exist.</summary>
    internal readonly record struct Resolved(
        string Viewpoint, bool IsMannequin, bool FacingAway, List<byte[]> Packets);

    /// <summary>
    /// Reads a StaticViewRequest and returns what to send back — the reply, and the subject-mark
    /// teleport when the shot asserts one.
    ///
    /// The opcode is already consumed by the caller; <paramref name="body"/> starts at the
    /// viewpoint string, which is the usual u32 length + raw bytes.
    /// </summary>
    public static List<byte[]> Handle(ReadOnlySpan<byte> body) => Resolve(body).Packets;

    /// <summary>
    /// The same, plus what the caller needs to know about the SUBJECT: whether this screen frames
    /// the yard ghost, and whether it wants it turned away. Split out rather than folded in
    /// because the mannequin has to be spawned and dressed BEFORE the camera cut arrives, and
    /// that is the caller's job — this file owns the camera and nothing else.
    /// </summary>
    internal static Resolved Resolve(ReadOnlySpan<byte> body)
    {
        if (!TryReadString(body, out string viewpoint))
        {
            Console.WriteLine(
                $"[zone]    StaticViewRequest truncated, {body.Length} bytes — not answering");
            return new Resolved(string.Empty, false, false, []);
        }

        // ROUND 21. Two viewpoints, the reference's bytes, nothing else answered. See
        // ReferenceViewpointsOnly for why these are pasted rather than computed.
        if (UseReferenceCameras)
        {
            if (ReferenceShots.TryGetValue(viewpoint, out (byte[] Reply, byte[] Mark) reference))
            {
                Console.WriteLine(
                    $"[zone]    StaticViewRequest \"{viewpoint}\" -> reference camera verbatim "
                        + $"({reference.Reply.Length} B) + subject mark "
                        + $"({reference.Mark.Length} B)");

                return new Resolved(
                    viewpoint,
                    IsMannequin: false,
                    FacingAway: false,
                    [(byte[])reference.Reply.Clone(), (byte[])reference.Mark.Clone()]);
            }

            // Once per name per process. The reference answers NONE of these and its client is
            // fine — the screen inherits the kotkdefault camera, which is the whole point.
            if (UnansweredLogged.Add(viewpoint))
            {
                Console.WriteLine(
                    $"[zone]    StaticViewRequest \"{viewpoint}\" — not answered, as the reference "
                        + "does not answer it either; this screen inherits the kotkdefault camera "
                        + "(logged once per name)");
            }

            return new Resolved(viewpoint, false, false, []);
        }

        if (!TryGetShot(viewpoint, out Shot shot))
        {
            // Not an error: the client's sender does not touch the camera, so an unanswered
            // request leaves the previous shot up. Logged because the name list is open and a
            // new one here is worth adding to the table.
            Console.WriteLine(
                $"[zone]    StaticViewRequest \"{viewpoint}\" — no shot defined, inheriting the "
                    + "previous camera");
            return new Resolved(viewpoint, false, false, []);
        }

        Composed view = Compose(shot);
        (float f1, float f2) = AimOffsets(viewpoint, shot, view);

        // The LOOK-AT point is logged next to the subject base on purpose: a frame analysis once
        // read the subject base (the mannequin's foot level, 506.00) as the aim point and
        // concluded every close-up aimed at a constant height. Both are on the line now, with the
        // aim offsets actually sent.
        float lookAtY = shot.SubjectY + shot.LookAtHeight;

        Console.WriteLine(
            $"[zone]    StaticViewRequest \"{viewpoint}\" -> subject "
                + $"({shot.SubjectX:0.00}, {shot.SubjectY:0.00}, {shot.SubjectZ:0.00}) "
                + $"lookAt ({shot.SubjectX:0.00}, {lookAtY:0.00}, {shot.SubjectZ:0.00}) "
                + $"eye ({view.EyeX:0.00}, {view.EyeY:0.00}, {view.EyeZ:0.00}) "
                + $"d={view.Distance:0.00} fov={shot.Fov:0.0} frameX={shot.FrameX:0.00} "
                + $"f1={f1:0.000} f2={f2:0.000} "
                + $"enabled_flag={(shot.HideSubject ? 1 : ShowSubject)}"
                + MarkNote(shot));

        var replies = new List<byte[]>();

        // The mark goes FIRST. The camera is composed around where the subject is meant to be,
        // so moving it afterwards would leave a frame aimed at the old position.
        if (shot.PinsSubject && PinSubjectToMark)
        {
            replies.Add(SubjectMark(shot));
        }

        replies.Add(Reply(shot, view, f1, f2));

        return new Resolved(
            viewpoint,
            shot.IsMannequin,
            FacingAway: viewpoint == "kotkappearancegearback",
            replies);
    }

    /// <summary>
    /// Why no mark was sent. It used to be a hardcoded else-branch, so EVERY line — first visit
    /// included — claimed "(already on mark)", which would have hidden a real "the camera never
    /// moved" case.
    /// </summary>
    private static string MarkNote(Shot shot) =>
        !shot.PinsSubject ? " (shot does not pin the subject)"
        : !PinSubjectToMark ? " (subject pinning disabled)"
        : " +mark";

    private static bool TryGetShot(string viewpoint, out Shot shot)
    {
        if (UseYardMannequin && MannequinViewpoints.TryGetValue(viewpoint, out shot))
        {
            return true;
        }

        // The PLAY / queue screens frame the HELICOPTER, not a character — the retail queue
        // screen has no character in it at all.
        if (viewpoint is "kotkgamemodes" or "kotkbrduos")
        {
            shot = Overhead();
            return true;
        }

        if (viewpoint == "kotkappearancegearback")
        {
            shot = YardFromBehind();
            return true;
        }

        return Viewpoints.TryGetValue(viewpoint, out shot);
    }

    /// <summary>What actually goes on the wire, once the shot has been inverted into it.</summary>
    private readonly record struct Composed(
        float TargetX, float TargetY, float TargetZ,
        float Yaw, float Pitch, float Distance,
        float EyeX, float EyeY, float EyeZ);

    /// <summary>
    /// Turns a composed shot into the packet's aim point, angles and distance.
    ///
    /// <b>Why this is not just "send the subject as the target".</b> The client aims the camera
    /// AT <c>target</c>, so whatever the target is lands dead centre of frame. The menu needs the
    /// subject in the right third, clear of the menu column — so the target cannot be the
    /// subject. Nor can it be the subject moved sideways: <c>eye = target + d*dir(...)</c> means
    /// shifting the target shifts the eye by the same vector and the shot merely translates,
    /// leaving the subject centred exactly as before.
    ///
    /// What works is to fix the EYE where the shot wants it, swing the aim direction off the
    /// subject by <see cref="Shot.OffCentre"/>, and then solve for the target that puts the eye
    /// back there:
    ///
    /// <code>
    ///   eye    = subject + distance * dir(cameraBearing, cameraPitch)     // where we want it
    ///   aim    = direction from eye to the pivot, swung left by OffCentre
    ///   target = eye + |eye -> pivot| * aim
    ///   yaw    = bearing(target -> eye)                                   // inverse of the client's
    ///   pitch  = elevation(target -> eye)
    /// </code>
    ///
    /// Feeding those back through the client's own formula reproduces the eye exactly, which is
    /// the check worth making if this is ever changed.
    /// </summary>
    private static Composed Compose(Shot shot)
    {
        float pivotX = shot.SubjectX;
        float pivotY = shot.SubjectY + shot.PivotHeight;
        float pivotZ = shot.SubjectZ;

        (float dx, float dz) = Direction(shot.CameraBearing);
        float horizontal = MathF.Cos(shot.CameraPitch) * shot.Distance;

        float eyeX = pivotX + horizontal * dx;
        float eyeY = pivotY + shot.Distance * MathF.Sin(shot.CameraPitch);
        float eyeZ = pivotZ + horizontal * dz;

        // Eye -> pivot, and the same direction swung so the subject falls to the RIGHT of frame.
        // Bearings increase clockwise here, so aiming at a SMALLER bearing than the subject is
        // what pushes the subject right.
        float toPivotX = pivotX - eyeX;
        float toPivotY = pivotY - eyeY;
        float toPivotZ = pivotZ - eyeZ;

        float range = MathF.Sqrt(toPivotX * toPivotX + toPivotY * toPivotY + toPivotZ * toPivotZ);
        float aimBearing = MathF.Atan2(toPivotX, toPivotZ) - shot.OffCentre;
        float aimPitch = MathF.Asin(Math.Clamp(toPivotY / range, -1f, 1f));

        (float ax, float az) = Direction(aimBearing);
        float aimHorizontal = MathF.Cos(aimPitch) * range;

        float targetX = eyeX + aimHorizontal * ax;
        float targetY = eyeY + range * MathF.Sin(aimPitch);
        float targetZ = eyeZ + aimHorizontal * az;

        // Invert the client's formula: from the target, which way and how far is the eye?
        float backX = eyeX - targetX;
        float backY = eyeY - targetY;
        float backZ = eyeZ - targetZ;

        float distance = MathF.Sqrt(backX * backX + backY * backY + backZ * backZ);

        return new Composed(
            targetX, targetY, targetZ,
            Yaw: MathF.Atan2(backX, backZ),
            Pitch: MathF.Asin(Math.Clamp(backY / distance, -1f, 1f)),
            Distance: distance,
            eyeX, eyeY, eyeZ);
    }

    /// <summary>
    /// The pair that goes in <c>unk_f32_1</c> / <c>unk_f32_2</c>, either the shot's static values
    /// or — for the mannequin and overhead shots — computed from the composed eye.
    /// </summary>
    private static (float AimSide, float AimUp) AimOffsets(
        string viewpoint, Shot shot, Composed view)
    {
        if (!shot.AimAuto)
        {
            return (shot.AimSide, shot.AimUp);
        }

        (float aimSide, float aimUp) = ComputeAimOffsets(
            viewpoint,
            view.EyeX, view.EyeY, view.EyeZ,
            shot.SubjectX, shot.SubjectY + shot.LookAtHeight, shot.SubjectZ);

        // ComputeAimOffsets puts the subject dead centre; this slides it to where retail wants
        // it, without moving the camera. Positive slides RIGHT — see AimSideForFrameX.
        aimSide += shot.AimSideOffset;

        // Vertical: the trim is 0.00 now that each close-up aims level with its own eye height.
        // The line stays so a genuinely CONSTANT vertical error has one knob.
        if (shot.IsMannequin && shot.Distance <= 2.5f)
        {
            aimUp += MannequinCloseupUpTrim;
        }

        // ComputeAimOffsets checks what IT produced; the COMPOSED total is what goes on the wire,
        // so it gets the same check. The worst case in the shipped table is ~0.23, on the
        // full-body 74%-X roots.
        WarnIfLarge(viewpoint, aimSide, aimUp, "composed ");

        return (aimSide, aimUp);
    }

    /// <summary>
    /// The aim-offset pair for an auto-aimed shot, measured against the client's FIXED baseline
    /// of "aim at the local player's feet".
    ///
    /// <para>
    /// <b>That baseline is a measurement, not an assumption</b> (2026-08-12 shotqueue login
    /// sweep): the client keeps aiming at the player's feet regardless of the target we compose —
    /// the control run kept the character dead-centre-at-feet despite a 0.42 rad composed
    /// off-centre. The menu character is never anywhere but the lobby mark (see
    /// <see cref="PinSubjectToMark"/>), so the baseline is a known point. Same sweep established
    /// the two fields: <c>aimUp</c> positive rotates the aim UP (+0.5 put a mountainside where
    /// the ground had been — this is how retail frames a chest instead of boots), and
    /// <c>aimSide</c> positive yaws the aim LEFT so the subject slides RIGHT (-0.5 pushed the
    /// subject out the left edge). Both in radians.
    /// </para>
    /// <para>
    /// The proven calibration range is only ±0.5 rad. Larger values are still sent — clamping
    /// would hide the problem — but they are warned, and they are the first suspect when a shot
    /// lands wrong.
    /// </para>
    /// </summary>
    private static (float AimSide, float AimUp) ComputeAimOffsets(
        string viewpoint,
        float eyeX, float eyeY, float eyeZ,
        float lookAtX, float lookAtY, float lookAtZ)
    {
        float bx = LobbyX - eyeX;
        float by = LobbyY - eyeY;
        float bz = LobbyZ - eyeZ;
        float baseLength = MathF.Sqrt(bx * bx + by * by + bz * bz);
        float baseYaw = MathF.Atan2(bx, bz);
        float basePitch = MathF.Asin(Math.Clamp(by / baseLength, -1f, 1f));

        float dx = lookAtX - eyeX;
        float dy = lookAtY - eyeY;
        float dz = lookAtZ - eyeZ;
        float length = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        float desiredYaw = MathF.Atan2(dx, dz);
        float desiredPitch = MathF.Asin(Math.Clamp(dy / length, -1f, 1f));

        float aimSide = WrapToPi(baseYaw - desiredYaw);
        float aimUp = desiredPitch - basePitch;

        WarnIfLarge(viewpoint, aimSide, aimUp, string.Empty);

        return (aimSide, aimUp);
    }

    private static void WarnIfLarge(string viewpoint, float aimSide, float aimUp, string prefix)
    {
        if (MathF.Abs(aimSide) > 0.65f || MathF.Abs(aimUp) > 0.75f)
        {
            Console.WriteLine(
                $"[zone]    [STATICVIEW] {prefix}aim offsets large for \"{viewpoint}\": "
                    + $"f1={aimSide:0.000} f2={aimUp:0.000} — outside the proven ±0.5 "
                    + "calibration range");
        }
    }

    /// <summary>Wraps an angle difference into (-pi, pi].</summary>
    private static float WrapToPi(float angle)
    {
        float t = (((angle + MathF.PI) % (2f * MathF.PI)) + (2f * MathF.PI)) % (2f * MathF.PI);
        return t - MathF.PI;
    }

    /// <summary>Unit direction for a bearing, <c>atan2(dx, dz)</c> — the convention used
    /// everywhere in this server and confirmed against the client's own sin/cos order.</summary>
    private static (float X, float Z) Direction(float bearing) =>
        (MathF.Sin(bearing), MathF.Cos(bearing));

    /// <summary>StaticViewReply (0xea 0x02 0x00).</summary>
    private static byte[] Reply(Shot shot, Composed view, float aimSide, float aimUp)
    {
        var w = new PacketWriter(64);
        w.WriteUInt8(0xEA);
        w.WriteUInt8(0x02);
        w.WriteUInt8(0x00);

        // 0 is "granted". Any other value takes the client's error branch, which prints
        // "Request static view failed: %s" and leaves the camera alone.
        w.WriteUInt32(0);                               // state

        w.WriteSingle(view.TargetX);                    // target_x
        w.WriteSingle(view.TargetY);                    // target_y
        w.WriteSingle(view.TargetZ);                    // target_z

        // The client sums these two before taking sin/cos, so the split is free. Kept as "where
        // the subject faces" + "the rest" because it mirrors StaticViewLocations.txt, which
        // carries PLAYER_HEADING and CAMERA_HEADING as separate columns, and because yaw_base
        // alone is what lands at camera+0x164.
        w.WriteSingle(shot.SubjectHeading);             // yaw_base
        w.WriteSingle(view.Yaw - shot.SubjectHeading);  // yaw_offset

        w.WriteSingle(view.Pitch);                      // pitch
        w.WriteSingle(view.Distance);                   // distance

        // camera+0x150 / +0x154, followed by a hardcoded (0.0f, 1.0f) the apply writes itself.
        //
        // SUPERSEDED NOTE, kept because it records what was true when it was written and what
        // changed: "The mode-0x26 constructor zeroes both, so zero is the client's own default
        // and the only value known not to change anything. Their role is unsettled — a
        // screen-space offset and a camera euler pair are both live readings — so they stay at
        // the default and the off-centre framing is composed out of geometry instead."
        //
        // Their role is no longer unsettled. The 2026-08-12 shotqueue login sweep swept them
        // directly and they are an AIM-OFFSET PAIR against the client's aim-at-the-player's-feet
        // baseline — see ComputeAimOffsets. Every retail framing measurement on the TS side is
        // expressed against them, so sending zeroes here would discard the whole calibration.
        // The shots that still want the geometry-only mechanism send zeroes anyway, because
        // their Shot carries 0 in both fields.
        w.WriteSingle(aimSide);                         // unk_f32_1 — aimSide, radians
        w.WriteSingle(aimUp);                           // unk_f32_2 — aimUp, radians

        w.WriteSingle(shot.Fov);                        // unk_f32_3 — FOV, degrees
        w.WriteUInt32(0);                               // unk_dword_1 — not read by the apply
        w.WriteUInt8(shot.HideSubject ? (byte)1 : ShowSubject);   // enabled_flag

        return w.ToArray();
    }

    /// <summary>
    /// ClientUpdate_UpdateLocation (0x11 0x000a) placing the character on the shot's mark,
    /// with <c>trigger_loading_screen = FALSE</c>. Same layout as
    /// <see cref="ZoneWorldTransfer"/>'s; only the coordinates and that flag differ.
    ///
    /// <para>
    /// Sub-id corrected from big-endian <c>00 0a</c> to little-endian <c>0a 00</c>. See the note
    /// on <c>ZoneWorldTransfer.UpdateLocation</c> — this packet was never dispatched, so every
    /// menu shot has been composed without the character ever being moved to its mark.
    /// </para>
    /// </summary>
    private static byte[] SubjectMark(Shot shot)
    {
        var w = new PacketWriter(48);
        w.WriteUInt8(0x11);
        w.WriteUInt8(0x0A);
        w.WriteUInt8(0x00);

        w.WriteVector4(shot.SubjectX, shot.SubjectY, shot.SubjectZ, 1f);   // position

        // Quaternion about Y, the same form ZoneSendSelf writes. A raw euler here would be a
        // different packet's convention.
        float half = shot.SubjectHeading * 0.5f;
        w.WriteVector4(0f, MathF.Sin(half), 0f, MathF.Cos(half));          // rotation

        // TRAILER — named from the client's own reader, ClientUpdate sub-dispatcher
        // FUN_140404f20 `case 10:` (round 21 camera-re; see
        // docs/ghidra-knowledge\05-staticview-camera.md §5). The three bytes are NOT
        // {trigger_loading_screen, u8, bool}; that label was on the wrong byte:
        //
        //   [0] apply_position  — `if (byte0 != 0 && localPlayer != null) { ...teleport... }`.
        //                         ZERO MEANS THE PACKET MOVES NOBODY. The reference writes 01.
        //   [1] unk_u8_1        — copied to localPlayer+0x5b0 when it differs. Reference: 00.
        //   [2] trigger_loading_screen — sets the game flag at +0x38ef1, the same flag the
        //                         "Finished waiting for location update" path sets. Reference: 00,
        //                         which is why the reference's menu shows no loading screen. h1emu's schema
        //                         DEFAULTS this to true, which is the real 2026-08-12 "menu trap".
        w.WriteBool(MarkAppliesPosition);                                  // apply_position
        w.WriteUInt8(0);                                                   // unk_u8_1
        w.WriteBool(false);                                                // trigger_loading_screen

        return w.ToArray();
    }

    /// <summary>
    /// Writes every shot's packets to <paramref name="directory"/>, driven through
    /// <see cref="Handle"/> so the request reader is exercised too. Used by
    /// <c>LoginServer.exe --dump-staticview</c>; see the note at that call site for why.
    /// </summary>
    public static void Dump(string directory)
    {
        Directory.CreateDirectory(directory);

        IEnumerable<string> names = Viewpoints.Keys
            .Concat(MannequinViewpoints.Keys)
            .Concat(ReferenceShots.Keys)
            .Append("kotkappearancegearback")
            .Distinct(StringComparer.Ordinal);

        foreach (string viewpoint in names)
        {
            byte[] name = System.Text.Encoding.UTF8.GetBytes(viewpoint);
            var request = new PacketWriter(name.Length + 8);
            request.WriteUInt32((uint)name.Length);
            foreach (byte b in name)
            {
                request.WriteUInt8(b);
            }

            int index = 0;
            foreach (byte[] packet in Handle(request.ToArray()))
            {
                string path = Path.Combine(
                    directory, $"staticview_{viewpoint}_{index++}_0x{packet[0]:x2}.bin");
                File.WriteAllBytes(path, packet);
                Console.WriteLine($"[dump] {path} ({packet.Length} bytes)");
            }
        }
    }

    /// <summary>
    /// <b>The boot fingerprint for the menu cameras</b>, so a click-test log proves which binary
    /// was running. Called from <c>ZoneMenuReplies.SelfCheck</c> so the whole wave prints under
    /// one <c>[MENU]</c> grep.
    ///
    /// <para>
    /// It also runs the one verification this wave could not do offline any other way: our
    /// <see cref="SubjectMark"/> writer is fed the reference's own coordinates and heading and
    /// the result is diffed against the reference's 38 captured bytes. The expected answer is "identical
    /// except the trailer byte" — see <see cref="KotkDefaultMark"/> — and anything else means the
    /// UpdateLocation layout has drifted.
    /// </para>
    /// </summary>
    public static void ReferenceCameraSelfCheck()
    {
        if (!UseReferenceCameras)
        {
            Console.WriteLine(
                "[MENU] reference cameras: OFF (ReferenceViewpointsOnly=false) — the per-screen "
                    + $"tables are answering {Viewpoints.Count + MannequinViewpoints.Count} "
                    + "viewpoints from our own orbit calibration.");
            return;
        }

        Console.WriteLine(
            $"[MENU] reference cameras: kotkdefault {KotkDefaultReply.Length}B "
                + $"md5={ZoneMenuReplies.Md5(KotkDefaultReply)}, kotkgamemodes "
                + $"{KotkGameModesReply.Length}B md5={ZoneMenuReplies.Md5(KotkGameModesReply)}; "
                + $"marks {KotkDefaultMark.Length}B md5={ZoneMenuReplies.Md5(KotkDefaultMark)} / "
                + $"{KotkGameModesMark.Length}B md5={ZoneMenuReplies.Md5(KotkGameModesMark)}; "
                + $"mannequin={UseYardMannequin && ZoneMannequin.Enabled}, every other viewpoint "
                + "unanswered by design");

        // Our writer, fed the reference's numbers. Heading 0 because the reference's rotation quaternion is the identity.
        byte[] ours = SubjectMark(
            new Shot(
                SubjectX: -31.53f,
                SubjectY: 506.42f,
                SubjectZ: 279.72f,
                SubjectHeading: 0f,
                PivotHeight: 0f,
                CameraBearing: 0f,
                CameraPitch: 0f,
                Distance: 0f,
                OffCentre: 0f,
                Fov: DefaultFov,
                PinsSubject: true));

        int differing = 0;
        int compared = Math.Min(ours.Length, KotkDefaultMark.Length);

        for (int i = 0; i < compared; i++)
        {
            if (ours[i] != KotkDefaultMark[i])
            {
                differing++;
            }
        }

        // The x/z floats differ in their last mantissa bit or two because the reference's are the exact
        // singles the reference server held and ours are parsed from the decimals in the spec, so the
        // comparison that matters is LENGTH and STRUCTURE, reported plainly either way.
        Console.WriteLine(
            ours.Length == KotkDefaultMark.Length
                ? $"[MENU] UpdateLocation writer check: ours {ours.Length} B vs the reference's "
                    + $"{KotkDefaultMark.Length} B — same length, {differing} byte(s) differ "
                    + $"(ours {Convert.ToHexString(ours).ToLowerInvariant()}); the marks on the "
                    + "wire are the reference's bytes, not this writer's."
                : $"[MENU] ⚠️ UpdateLocation writer check: ours {ours.Length} B vs the reference's "
                    + $"{KotkDefaultMark.Length} B — LENGTH MISMATCH, the 0x110a layout has "
                    + "drifted.");

        FramingSelfCheck();
    }

    // ===========================================================================================
    // FRAMING PREDICTION — round 21 camera-re, from the 1087 client's own code.
    // Full derivation: docs/ghidra-knowledge\05-staticview-camera.md
    // ===========================================================================================

    /// <summary>
    /// The client's render aspect. The mode-0x26 camera hands <c>fov</c> straight to
    /// <c>FUN_1404daec0(view, fov, 2)</c> as the VERTICAL field of view in degrees; the
    /// horizontal half-angle is therefore <c>atan(tan(fov/2) * aspect)</c>. 16:9 is what the
    /// retail stills in <c>reference_stills\menu_spec\</c> were captured at (1920x1080).
    /// </summary>
    private const float FrameAspect = 16f / 9f;

    /// <summary>Nominal standing height of the KOTK character model, metres — used only to say
    /// where the HEAD lands, since the client aims at the entity origin (the feet).</summary>
    private const float SubjectHeightM = 1.8f;

    /// <summary>
    /// <b>Where the marked character actually lands on screen</b>, computed with the convention
    /// read out of the 1087 binary rather than out of this file's older orbit model.
    ///
    /// <para>
    /// The mode-0x26 camera (<c>FUN_1406e6070</c>, its per-frame update) does exactly three
    /// things with the reply: it parks the eye at <c>+0x140</c>, it aims at the LOCAL PLAYER
    /// every frame — <c>yaw = atan2(dx,dz) + aim_side</c>, <c>pitch = atan2(dy,|dxz|) +
    /// aim_up</c> — and it sets the lens from <c>+0x160</c>. So the subject's angular offset
    /// from the optical axis is <b>exactly</b> <c>(-aim_side, -aim_up)</c>, independent of
    /// distance, and the screen position follows from a plain perspective projection.
    /// </para>
    /// <para>
    /// Signs: a POSITIVE <c>aim_side</c> puts the subject RIGHT of centre and a POSITIVE
    /// <c>aim_up</c> puts it LOW in frame. Three independent confirmations —
    /// <see cref="AimSideForFrameX"/>'s two click-test measurements, and the reference's own
    /// <c>kotkdefault</c> bytes, whose <c>aim_side = +0.499</c> reproduces the retail main menu
    /// (character in the right third, menu column clear on the left).
    /// </para>
    /// </summary>
    private static void FramingSelfCheck()
    {
        foreach ((string name, (byte[] reply, byte[] mark)) in ReferenceShots)
        {
            PrintFraming(name, reply, mark);
        }
    }

    private static void PrintFraming(string viewpoint, byte[] reply, byte[] mark)
    {
        // ea 02 00 | u32 state | 11 x f32 | u8 enabled_flag
        if (reply.Length < 52 || mark.Length < 38)
        {
            Console.WriteLine(
                $"[MENU] ⚠️ framing prediction: {viewpoint} — reply {reply.Length} B / mark "
                    + $"{mark.Length} B, not the 52/38 shape; skipped.");
            return;
        }

        float F(byte[] b, int index) => BitConverter.ToSingle(b, index);

        float targetX = F(reply, 7);
        float targetY = F(reply, 11);
        float targetZ = F(reply, 15);
        float yawBase = F(reply, 19);
        float yawOffset = F(reply, 23);
        float pitch = F(reply, 27);
        float distance = F(reply, 31);
        float aimSide = F(reply, 35);
        float aimUp = F(reply, 39);
        float fov = F(reply, 43);

        // FUN_140aa4020: eye = target + distance * (cos(p)sin(A), sin(p), cos(p)cos(A)),
        // A = yaw_base + yaw_offset. With distance 0 the target IS the eye.
        float a = yawBase + yawOffset;
        float eyeX = targetX + (distance * MathF.Cos(pitch) * MathF.Sin(a));
        float eyeY = targetY + (distance * MathF.Sin(pitch));
        float eyeZ = targetZ + (distance * MathF.Cos(pitch) * MathF.Cos(a));

        // 11 0a 00 | f32 x,y,z,w — the subject's feet.
        float markX = F(mark, 3);
        float markY = F(mark, 7);
        float markZ = F(mark, 11);

        // The optical axis, exactly as FUN_1406e6070 builds it every frame: aim at the local
        // player (who is standing on the mark), then add the two offsets.
        float mdx = markX - eyeX;
        float mdy = markY - eyeY;
        float mdz = markZ - eyeZ;
        float axisYaw = MathF.Atan2(mdx, mdz) + aimSide;
        float axisPitch = MathF.Atan2(mdy, MathF.Sqrt((mdx * mdx) + (mdz * mdz))) + aimUp;

        (float X, float Y) feet = Project(
            eyeX, eyeY, eyeZ, markX, markY, markZ, axisYaw, axisPitch, fov);
        (float X, float Y) head = Project(
            eyeX, eyeY, eyeZ, markX, markY + SubjectHeightM, markZ, axisYaw, axisPitch, fov);

        // Visible if the vertical span [head..feet] overlaps the frame at all and the column is on
        // screen. The feet legitimately sit at or just past the bottom edge in the reference shot.
        bool inFrame = feet.X is >= 0f and <= 1f && head.Y <= 1f && feet.Y >= 0f;

        float range = MathF.Sqrt(
            ((markX - eyeX) * (markX - eyeX))
                + ((markY - eyeY) * (markY - eyeY))
                + ((markZ - eyeZ) * (markZ - eyeZ)));

        Console.WriteLine(
            $"[MENU] framing prediction: {viewpoint} mark at screen "
                + $"({feet.X * 100f:F1}%, {feet.Y * 100f:F1}%) — "
                + (inFrame ? "IN FRAME" : "OUT OF FRAME")
                + $" (feet; head at ({head.X * 100f:F1}%, {head.Y * 100f:F1}%), "
                + $"eye {range:F2} m away, fov {fov:F0}, aim ({aimSide:F3}, {aimUp:F3}))");
    }

    /// <summary>
    /// Perspective-projects a world point that the mode-0x26 camera is aiming at with the given
    /// aim offsets. Returns the point's position as a fraction of frame width / height, origin
    /// top-left. Values outside 0..1 are off screen and are reported as such rather than clamped.
    /// </summary>
    private static (float X, float Y) Project(
        float eyeX,
        float eyeY,
        float eyeZ,
        float pointX,
        float pointY,
        float pointZ,
        float axisYaw,
        float axisPitch,
        float fovDegrees)
    {
        float dx = pointX - eyeX;
        float dy = pointY - eyeY;
        float dz = pointZ - eyeZ;
        float horizontal = MathF.Sqrt((dx * dx) + (dz * dz));

        float relYaw = MathF.Atan2(dx, dz) - axisYaw;
        float relPitch = MathF.Atan2(dy, horizontal) - axisPitch;

        float tanHalfV = MathF.Tan(fovDegrees * 0.5f * (MathF.PI / 180f));
        float tanHalfH = tanHalfV * FrameAspect;

        // Positive aim_side => subject right of centre => a NEGATIVE relative yaw is to the right.
        float x = 0.5f - (0.5f * MathF.Tan(relYaw) / tanHalfH);
        float y = 0.5f - (0.5f * MathF.Tan(relPitch) / tanHalfV);
        return (x, y);
    }

    /// <summary>u32 length + raw bytes, the standard string on this protocol.</summary>
    private static bool TryReadString(ReadOnlySpan<byte> body, out string value)
    {
        value = string.Empty;
        if (body.Length < 4)
        {
            return false;
        }

        uint length = BitConverter.ToUInt32(body[..4]);
        if (length > (uint)(body.Length - 4))
        {
            return false;
        }

        value = System.Text.Encoding.UTF8.GetString(body.Slice(4, (int)length));
        return true;
    }
}
