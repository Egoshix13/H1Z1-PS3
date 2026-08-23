using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// Ui.ExecuteScript (0x1a 0x07) — asks the CLIENT to run a named script with arguments.
///
/// Found while reading the 0x17 0x06 schema block, not looked for. It matters because it is a
/// mechanism nothing in the console trail tried: every attempt there went through the INPUT
/// path (keybinding, action record, permission byte) and that path was eventually proven dead —
/// `ToggleDebugConsole` never fires while `Escape` and `M` do, measured with a validated trace.
///
/// This does not touch input at all. If the client will execute a named script on request, then
/// `Console:StartDebugConsole` — the exact string `FUN_140474ad0` passes to the Lua dispatcher,
/// and which `ScriptsBase.bin` defines — becomes reachable from the server.
///
/// ══ ROUND 22: THIS ROUTE IS DEAD, AND IT WAS MEASURED, NOT ASSUMED. DO NOT SPEND ANOTHER RUN. ══
///
/// The three doubts this file was written with are all now answered:
///
///   1. <b>0x1a IS dispatched.</b> `findings.md:4487` — the PE jump table maps opcode 0x1a to
///      slot 15, not the unhandled slot 165 that silently swallows `0x0a AdminBase`.
///      `ghidra-knowledge/02-decompiled-functions-by-subsystem.md:53` names the handler
///      (`FUN_140a00c30`). So the packet reaches code.
///   2. <b>And the client still does nothing with it.</b> `findings.md:6542-6548`, a CLEAN
///      NEGATIVE with an instrument that was proven live in the same session: a devconsole
///      `consoletest` fired `Console:Show / StartDebugConsole / Update / Hide` at a connected
///      in-world client on BOTH sub-opcode widths (`0x1a07` and `0x1a0700`) — 8 packets, all
///      confirmed sent — and an 8,961-line ConDump capture (which recorded 6,104 per-frame
///      `GetInventoryShown` polls and the user's real inventory toggle, so it was capturing)
///      showed <b>ZERO</b> Console:/ExecuteScript reaction.
///   3. The sub-opcode inference is therefore untested rather than wrong, and it does not matter.
///
/// <b>What actually opens the console</b> is a client-side in-memory patch of the toggle
/// function's gate (`FUN_1409d2fd0` / RVA 0x9d2fd0, gate JNZ at RVA 0x9d300c, 0x75 → 0xEB) plus a
/// `CreateRemoteThread` call of the toggle: `tools/ToggleConsole\console-hotkey.cmd`,
/// then <b>F8</b> in game. On-disk patching is rejected by BattlEye; in-memory is tolerated.
/// User-confirmed end to end on 2026-08-13 (`findings.md:6654`). Nothing this server sends can do
/// it, and <see cref="ZoneAdmin"/> carries the full evidence chain.
///
/// The builder below is kept because it is correct as far as the schema goes and costs nothing —
/// but nothing calls it, and a future wave that wants a client-side UI trigger should read the
/// negative above before reaching for it.
/// </summary>
internal static class ZoneUiExecuteScript
{
    /// <summary>
    /// The Lua entry point the keybind path calls. Defined in the client's own `ScriptsBase.bin`
    /// alongside `Console:Show`, `Console:Hide` and `Console:Update`.
    /// </summary>
    public const string StartDebugConsole = "Console:StartDebugConsole";

    public static byte[] Build(string script, params uint[] args)
    {
        var w = new PacketWriter(128 + script.Length);

        w.WriteUInt8(0x1A);                   // cPacketIdUiBase
        w.WriteUInt8(0x07);                   // Ui_ExecuteScript

        w.WriteString(script);                // string:u32 script

        w.WriteUInt32((uint)args.Length);     // list:u32 args
        foreach (uint arg in args)
        {
            w.WriteUInt32(arg);               // args[i].arg
        }

        return w.ToArray();
    }
}
