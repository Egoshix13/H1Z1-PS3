using System.Net;

namespace LoginServer.Zone;

/// <summary>
/// ROUND 34 (r34-wardrobe) — <b>a per-connection c2s/s2c opcode trace, off unless asked for.</b>
///
/// <para>
/// <b>Why it exists.</b> The round-34 brief asks for "the complete list of what our server sends
/// around a tile click, vs the reference's 17 clicks". the reference implementation's side of that question is answered by a
/// packet capture; ours was not answerable at all, because the only outbound log this server has
/// is <c>ZonePacketHandler.LogOutbound</c>, and on the PUSH path that line is SAMPLED — first
/// three, then every thirtieth (<c>SampleOutbound</c>). A census taken from a sampled log cannot
/// say "and nothing else", which is the exact claim a click investigation has to make.
/// </para>
/// <para>
/// <b>What it prints.</b> One line per zone packet in BOTH directions, with the millisecond
/// offset from this process's first traced packet, the direction, the wire-order opcode bytes,
/// the length and the first twelve bytes — plus a name for the packets this round cares about, so
/// a click window can be read without a decoder:
/// </para>
/// <code>
/// [S2C-TRACE] 127.0.0.1:52070  +41822  c2s  ad 31 00      22 B  ad31010000000000000001000000...  RequestSetSkinItemByItemId
/// [S2C-TRACE] 127.0.0.1:52070  +41857  s2c  ad 23 00      23 B  ad2301000000b20c0000...          SetSkinItem
/// [S2C-TRACE] 127.0.0.1:52070  +41866  s2c  06 05 00      49 B  0605001c000000...                ChatText
/// </code>
/// <para>
/// <b>It is OFF by default and it changes no bytes.</b> Turn it on for one run with the
/// environment variable <c>H1Z1_S2C_TRACE=1</c> — no rebuild, no switch flip — or set
/// <see cref="AlwaysOn"/> if a build should carry it. Under it the server writes one console line
/// per zone packet, which is ~2 KB/s in the menu and considerably more in the world; it is a
/// diagnostic, not a default.
/// </para>
/// </summary>
internal static class ZoneS2cTrace
{
    /// <summary>Compile-time force. Left <c>false</c>: a trace that is always on is a log this
    /// project would then have to keep forever (the never-delete-a-log law), and the click-test
    /// server.log is already 11,000 lines without it.</summary>
    private const bool AlwaysOn = false;

    /// <summary>The environment override, read once. <c>H1Z1_S2C_TRACE=1|true|on|yes</c>.</summary>
    private static readonly bool FromEnvironment = ReadEnvironment();

    private static readonly object Gate = new();
    private static long _firstTicks;
    private static long _traced;

    /// <summary>Whether the trace is running. Checked before any formatting work.</summary>
    internal static bool Enabled => AlwaysOn || FromEnvironment;

    /// <summary>How many packets the trace has printed this run — the number a report can
    /// quote.</summary>
    internal static long Traced => Interlocked.Read(ref _traced);

    private static bool ReadEnvironment()
    {
        string? value = Environment.GetEnvironmentVariable("H1Z1_S2C_TRACE");

        bool on = value is not null
            && (value.Equals("1", StringComparison.Ordinal)
                || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                || value.Equals("on", StringComparison.OrdinalIgnoreCase)
                || value.Equals("yes", StringComparison.OrdinalIgnoreCase));

        if (on)
        {
            Console.WriteLine(
                "[S2C-TRACE] ON (H1Z1_S2C_TRACE) — every zone packet in both directions is "
                    + "printed with a millisecond offset. This changes no bytes; it exists so a "
                    + "click window can be read as a census rather than a sample. Unset the "
                    + "variable to turn it off.");
        }

        return on;
    }

    /// <summary>A zone packet this server RECEIVED, before it is dispatched.</summary>
    internal static void Inbound(EndPoint remote, ReadOnlySpan<byte> zonePacket) =>
        Write(remote, "c2s", zonePacket);

    /// <summary>A zone packet this server is about to SEND, on any of the three paths.</summary>
    internal static void Outbound(EndPoint remote, ReadOnlySpan<byte> zonePacket) =>
        Write(remote, "s2c", zonePacket);

    private static void Write(EndPoint remote, string direction, ReadOnlySpan<byte> zonePacket)
    {
        if (!Enabled || zonePacket.IsEmpty)
        {
            return;
        }

        long now = Environment.TickCount64;

        lock (Gate)
        {
            if (_firstTicks == 0)
            {
                _firstTicks = now;
            }
        }

        Interlocked.Increment(ref _traced);

        int show = Math.Min(zonePacket.Length, 12);
        string hex = Convert.ToHexString(zonePacket[..show]).ToLowerInvariant();
        string opcode = zonePacket.Length >= 3
            ? $"{zonePacket[0]:x2} {zonePacket[1]:x2} {zonePacket[2]:x2}"
            : $"{zonePacket[0]:x2}         ";

        Console.WriteLine(
            $"[S2C-TRACE] {remote}  +{now - _firstTicks,-7} {direction}  {opcode}  "
                + $"{zonePacket.Length,6} B  {hex,-24}  {Name(zonePacket)}");
    }

    /// <summary>
    /// A name for the packets a wardrobe / menu investigation reads, and an empty string for
    /// everything else. Deliberately small: this is not a decoder and must not grow into one —
    /// the authority for a layout is the capture decode, not a label in a trace.
    /// </summary>
    private static string Name(ReadOnlySpan<byte> p)
    {
        if (p.Length < 2)
        {
            return string.Empty;
        }

        return (p[0], p[1]) switch
        {
            (0xad, 0x31) => "Items.RequestSetSkinItemByItemId  (a TILE CLICK)",
            (0xad, 0x23) => "Items.SetSkinItem",
            (0xad, 0x22) => "Items.SetSkinItemManager  (MANAGER — drives the recomposite)",
            (0xad, 0x27) => "Items.SetCurrentSkinItemCollection  (MANAGER)",
            (0xad, 0x10) => "Items.SetAccountItemManager  (MANAGER)",
            (0xad, 0x14) => "Items.SetEscrowAccountItemManager",
            (0xad, 0x15) => "Items.AddEscrowAccountItem",
            (0x95, 0x01) => "Character.SetCharacterEquipment  (FULL DRESS — teardown)",
            (0x95, 0x02) => "Character.SetCharacterEquipmentSlot  (per slot)",
            (0x95, 0x03) => "Character.UnsetCharacterEquipmentSlot",
            (0x11, 0x02) => "ClientUpdate.ItemAdd",
            (0x11, 0x04) => "ClientUpdate.ItemDelete",
            (0x11, 0x0a) => "ClientUpdate.UpdateLocation",
            (0x87, 0x04) => "Loadout.SetLoadoutSlots",
            (0xa1, 0x05) => "Abilities.SetActivatableAbilityManager",
            (0xc9, 0x02) => "Container.InitEquippedContainers",
            (0xc9, 0x06) => "Container.UpdateEquippedContainer",
            (0xea, 0x01) => "StaticView.Request  (A SCREEN OR STRIP CHANGE)",
            (0xea, 0x02) => "StaticView.Reply",
            (0x06, 0x05) => "ChatText",
            (0xf1, _) => "UiEvent",
            _ => string.Empty,
        };
    }
}
