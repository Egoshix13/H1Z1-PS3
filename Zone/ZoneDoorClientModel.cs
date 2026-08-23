namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 36 (r36-doors) — a line-for-line model of the 2017 client's door component, so the
/// self-test can say what the LEAF DOES for a given sequence of our packets, not just what bytes
/// we sent.</b>
///
/// <para>
/// Everything here is transcribed from the read-only Ghidra decompiles and disassembly in
/// <c>out\wave20260822-r36\doors-evidence\</c> (<c>ghidra_r36_disasm.utf8.txt</c>,
/// <c>ghidra_r36_decompile.utf8.txt</c>, <c>ghidra_r36_dispatch_disasm.utf8.txt</c>) and round
/// 35's <c>ghidra_swing.txt</c> / <c>ghidra_tick.txt</c> / <c>ghidra_lerp.txt</c>. The component
/// is the 0xe0-byte object at <c>entity+0xf70</c>, built by <c>FUN_140b6fe30</c>, which copies
/// the entity's spawn transform into <c>comp+0x90..0xcc</c> ("Base" below).
/// </para>
///
/// <para><b>The four functions, with the parts that matter:</b></para>
/// <list type="number">
/// <item>
/// <b><c>FUN_140b705c0(comp, float closedYaw /* XMM1 */, bool open /* R8B */)</c> — the
/// <c>0f 51</c> DoorState apply.</b> Reached from the per-entity dispatcher
/// <c>FUN_140511f60</c> case 0x50, which at <c>0x140513b19</c> does
/// <c>MOVSS XMM1,[RBP+0x978]</c> = the parsed struct's +0x20 — <b>the packet's u32 at offset 10,
/// which is therefore a FLOAT: the closed yaw in radians</b> (the 08-14 note's "parsed but never
/// consumed" was the decompiler dropping a register argument) — and <c>MOVZX R8D,[RBP+0x97c]</c>
/// = the bool at offset 14, then <c>CALL FUN_140514f70</c>, which forwards XMM1 untouched
/// (<c>MOVAPS XMM6,XMM1 … MOVAPS XMM1,XMM6</c>) to this function. It then does, in order:
/// <code>
/// 0x140b705cb  comp+0x78 = XMM1                           // closed yaw
/// 0x140b705db  comp+0x74 = XMM1 + [0x1420d7ff8]           // open yaw = closed + 1.5707964 (+π/2)
/// if (open) {
/// 0x140b705fd    XMM1 = [0x1420d801c]                     // = 0xbfc90fdb = -1.5707964 (-π/2)
/// 0x140b70621    R = FUN_1403deca0(angle = XMM1, axis = [0x142af4190])   // Rodrigues, axis-angle
///                comp+0x90..0xcc = R * Base               // ⚠️ FOLDED INTO BASE, EVERY OPEN
/// }
///              comp+0x70 = 1                              // armed (never cleared)
///              open ? FUN_140533290(entity, 0x30) : entity+0x1ad8 &amp;= ~bit48
///              comp+0x7c = open ? comp+0x74 : comp+0x78   // current angle ASSIGNED to the target
///              comp+0xd0 = 1                              // ticking
/// </code>
/// </item>
/// <item>
/// <b><c>FUN_14053d8c0</c> → <c>FUN_140b70800(comp, 0)</c> — the <c>0f 0a</c>
/// UpdateCharacterState apply.</b> Masks the packet's state qword into <c>entity+0x1ad8</c> and,
/// if bit 48 changed, sets <c>comp+0xd0 = 1</c> and plays the Doors.txt open/close effect. It
/// touches neither <c>comp+0x7c</c> nor Base.
/// </item>
/// <item>
/// <b><c>FUN_140b70320(comp, float dt)</c> — the per-frame tick.</b> Runs only while
/// <c>comp+0x70 &amp;&amp; comp+0xd0</c>. <c>target = (entity+0x1ade &amp; 1) ? comp+0x74 :
/// comp+0x78</c>; <c>done = FUN_140b709f0(comp, dt, target)</c>; then at <c>0x140b7042d</c>
/// <c>XMM1 = comp+0x7c − comp+0x78</c> and <c>R = FUN_1403deca0(XMM1, axis)</c>; pushes
/// <c>R * Base</c> to the actor through <c>entity->vtable[+0x198]</c>; if done, clears
/// <c>comp+0xd0</c> and calls <c>FUN_140b708b0</c> (clears <c>comp+0x80</c> and a HUD byte —
/// no matrix work).
/// </item>
/// <item>
/// <b><c>FUN_140b709f0(comp, dt, target)</c> — the stepper.</b>
/// <c>if |cur − target| &lt; 0.01 { cur = target; return true }</c>;
/// <c>step = 2·dt · sign(target − cur)</c>; <c>cur += step</c>; <c>if |cur − target| ≤ |step|
/// { cur = target; return true }</c>. A fixed 2 rad/s; Doors.txt's TRANSITION_TIME_MS is never
/// read.
/// </item>
/// </list>
///
/// <para>
/// <b>What is drawn</b> is therefore <c>R(cur − closed) · R(fold) · Base</c>, where
/// <c>fold</c> is −π/2 times the number of <c>0f 51 open=1</c> packets the component has ever
/// applied. Rotations about one axis add, so the leaf's angle relative to its spawn pose is
/// <c>(cur − closed) + fold</c>. The closed yaw we put in the packet cancels out of that
/// difference — <b>it is a relative offset, radians, and 0 is correct</b>. The sign of the
/// swing is the client's: open is always closed + π/2 about the axis at <c>0x142af4190</c>
/// (a runtime-initialised unit vector — the static image holds zeros), with the pivot computed
/// by <c>FUN_140b6ff40</c> from the actor's own bounds. Doors.txt has no hinge column and the
/// server has no say in the direction.
/// </para>
///
/// <para>
/// <b>The 360° the user reported</b> (old per-press <c>0f 51</c> path): open#1 draws
/// <c>R(+π/2)·R(−π/2)·Base = Base</c> — nothing moves; close#1 draws <c>R(0)·R(−π/2)·Base</c>
/// — the leaf jumps to −90°; open#2 folds another −π/2 and draws −90° again; close#2 draws
/// −180°; … every close walks the leaf another 90° the same way and it has turned a full circle
/// after four open/close cycles. <see cref="ZoneWorldSelfTest"/> reproduces that sequence with
/// this model and asserts the round-36 wire does not.
/// </para>
/// </summary>
internal sealed class ZoneDoorClientModel
{
    /// <summary><c>DAT_1420d7ff8</c> = 0x3fc90fdb. Open yaw = closed yaw + this.</summary>
    public const float HalfPi = 1.5707964f;

    /// <summary><c>DAT_1420d801c</c> = 0xbfc90fdb. Folded into Base by every <c>0f 51</c> with
    /// open = 1 (<c>0x140b705fd</c>).</summary>
    public const float OpenFold = -1.5707964f;

    /// <summary><c>(dt + dt)</c> in <c>FUN_140b709f0</c>: 2 rad/s, 785 ms for a quarter turn.</summary>
    public const float RadiansPerSecond = 2f;

    /// <summary><c>DAT_1425b4704</c> = 0x3c23d70a = 0.01 rad, the "arrived" threshold.</summary>
    public const float Epsilon = 0.01f;

    /// <summary><c>comp+0x78</c>.</summary>
    public float ClosedYaw { get; private set; }

    /// <summary><c>comp+0x74</c>.</summary>
    public float OpenYaw { get; private set; }

    /// <summary><c>comp+0x7c</c>.</summary>
    public float Current { get; private set; }

    /// <summary>Radians folded into <c>comp+0x90..0xcc</c> by the open branch of
    /// <c>FUN_140b705c0</c>: <see cref="OpenFold"/> per <c>0f 51 open=1</c> applied.</summary>
    public float BaseFold { get; private set; }

    /// <summary><c>comp+0x70</c>. Set by <c>FUN_140b705c0</c> only, never cleared.</summary>
    public bool Armed { get; private set; }

    /// <summary><c>comp+0xd0</c>.</summary>
    public bool Ticking { get; private set; }

    /// <summary><c>entity+0x1ad8</c> bit 48 — <c>states7.doorState</c>.</summary>
    public bool StateBit48 { get; private set; }

    /// <summary>The angle the actor was LAST pushed (radians, relative to the spawn pose). Only
    /// the tick pushes; until it has, the entity stands at its spawn transform (0).</summary>
    public float Drawn { get; private set; }

    /// <summary>Doors.txt open/close effects played (<c>FUN_140b70800</c>).</summary>
    public int EffectsPlayed { get; private set; }

    /// <summary>Seconds the leaf spent moving in the most recent swing — the time from the first
    /// tick that changed <see cref="Drawn"/> to the tick that reported "arrived".</summary>
    public float LastSwingSeconds { get; private set; }

    /// <summary>Extremes of <see cref="Drawn"/> over the model's whole life.</summary>
    public float MinDrawn { get; private set; }

    /// <summary>Extremes of <see cref="Drawn"/> over the model's whole life.</summary>
    public float MaxDrawn { get; private set; }

    private float _swingClock;
    private bool _swingStarted;

    /// <summary>
    /// Applies one server packet the way the client's <c>0x0f</c> dispatcher would. Only the two
    /// door-relevant subs are modelled; anything else is ignored. The packet must name this door —
    /// the caller checks the guid.
    /// </summary>
    public void Apply(byte[] packet)
    {
        if (packet.Length == 15 && packet[0] == 0x0f && packet[1] == 0x51)
        {
            // FUN_140511f60 case 0x50: XMM1 = struct+0x20 = packet[10..14] as float, R8B = packet[14].
            DoorState(BitConverter.ToSingle(packet, 10), packet[14] != 0);
        }
        else if (packet.Length == 22 && packet[0] == 0x0f && packet[1] == 0x0a)
        {
            // FUN_140511f60 case 9 -> FUN_14053d8c0 (set = states, clear = ~states, both under
            // the applier's 0x0201010000000000 mask). Only bit 48 reaches the door component.
            ulong states = BitConverter.ToUInt64(packet, 10);
            UpdateCharacterState((states & (1UL << 48)) != 0);
        }
    }

    /// <summary><c>FUN_140b705c0</c>.</summary>
    private void DoorState(float closedYaw, bool open)
    {
        ClosedYaw = closedYaw;                          // 0x140b705cb
        OpenYaw = closedYaw + HalfPi;                   // 0x140b705db / 0x140b705e3

        if (open)
        {
            BaseFold += OpenFold;                       // 0x140b705fd .. the R * Base store
        }

        Armed = true;                                   // comp+0x70 = 1
        StateBit48 = open;                              // FUN_140533290(entity,0x30) / &= ~bit48
        Current = open ? OpenYaw : ClosedYaw;           // comp+0x7c = target
        Ticking = true;                                 // comp+0xd0 = 1
    }

    /// <summary><c>FUN_14053d8c0</c> → <c>FUN_140b70800(comp, 0)</c>.</summary>
    private void UpdateCharacterState(bool bit48)
    {
        if (bit48 == StateBit48)
        {
            return;                                     // "if bit 48 changed" — it did not
        }

        StateBit48 = bit48;

        // FUN_140b70800 runs only through the component, which exists only after
        // AddLightweightNpc carried useCollision > 0 (FUN_140515c10). Its body: +0xd0 = 1, then
        // the Doors.txt effect for the NEW bit. It does not need comp+0x70, but the TICK does.
        Ticking = true;
        EffectsPlayed++;
    }

    /// <summary><c>FUN_140b70320(comp, dt)</c>: one frame.</summary>
    public void Tick(float dt)
    {
        if (!Armed || !Ticking)
        {
            return;
        }

        float target = StateBit48 ? OpenYaw : ClosedYaw;
        float before = Current;
        bool done = Step(dt, target);

        // 0x140b7042d: XMM1 = comp+0x7c - comp+0x78; R(XMM1) * Base is pushed to the actor, and
        // Base already carries R(fold). Same axis, so the angles add.
        Drawn = (Current - ClosedYaw) + BaseFold;
        MinDrawn = Math.Min(MinDrawn, Drawn);
        MaxDrawn = Math.Max(MaxDrawn, Drawn);

        if (Current != before)
        {
            if (!_swingStarted)
            {
                _swingStarted = true;
                _swingClock = 0f;
            }

            _swingClock += dt;
        }

        if (done)
        {
            Ticking = false;                            // comp+0xd0 = 0, then FUN_140b708b0

            if (_swingStarted)
            {
                LastSwingSeconds = _swingClock;
                _swingStarted = false;
            }
        }
    }

    /// <summary><c>FUN_140b709f0(comp, dt, target)</c>.</summary>
    private bool Step(float dt, float target)
    {
        float cur = Current;
        float diff = Math.Abs(cur - target);

        if (diff < Epsilon)
        {
            Current = target;
            return true;
        }

        float step = (dt + dt) * (target < cur ? -1f : 1f);
        bool arrived = diff <= Math.Abs(step);
        Current = arrived ? target : cur + step;
        return arrived;
    }

    /// <summary>Ticks at 60 fps for <paramref name="seconds"/> of client time.</summary>
    public void Run(float seconds)
    {
        const float dt = 1f / 60f;

        for (float t = 0f; t < seconds; t += dt)
        {
            Tick(dt);
        }
    }

    /// <summary>Degrees, for the self-test's lines.</summary>
    public static float Degrees(float radians) => radians * (180f / MathF.PI);
}
