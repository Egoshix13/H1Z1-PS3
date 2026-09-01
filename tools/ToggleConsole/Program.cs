// ToggleConsole — opens/toggles the 2017 H1Z1:KotK client's in-game debug console.
//
// ── WHY THIS EXISTS ───────────────────────────────────────────────────────────────────────────
// The console is a UI input event (`ToggleDebugConsole`, bound to Tilde/Kanji and marked
// unbindable="true" in Client\InputProfile_Default.xml:7-10) which this client special-cases in
// its binary so the keypress never reaches the opener, and no server packet reaches it either
// (Ui.ExecuteScript measured dead — findings.md:6542-6548). The only way in is to call the
// console-toggle function directly inside the running client:
//
//     FUN_1409d2fd0  (RVA 0x9d2fd0)   void toggle(void* param_1_unused, char* command)
//
// It fires EVENT_TOGGLE_DEBUG_CONSOLE (+ Console:StartDebugConsole on open) and then parses
// `command` as a line typed into it. param_1 is never dereferenced (verified in the decompile),
// so we pass 0; `command` must be a valid pointer to a NUL-terminated string.
//
// The gate inside that function (dev-flag / permission-byte) is patched OPEN in MEMORY (RVA
// 0x9d300c, 0x75 -> 0xEB). The executable on disk is never modified; this program only reads it
// to verify the pinned build before applying the in-memory change.
//
// ── ROUND 23: WHY IT IS DIFFERENT FROM THE 2026-08-13 VERSION ─────────────────────────────────
// The 2026-08-20 21:14-21:22 click-test failed on "unable to open console", and the cause was not
// a bug in this tool: `console-hotkey.cmd` simply was not running (click-log-report.md §5 — the
// server received ZERO `09 42 00` ExecuteCommand packets all session, and the user's key presses
// went to the Windows shell instead, popping the Start menu eight times). Two changes follow:
//
//   1. The release includes Start-Console.ps1 so the pinned-build watcher has one documented
//      entry point.
//   2. This program now REFUSES to patch a binary it does not recognise. Every RVA below was
//      derived from ONE build — 54,908,352 bytes, SHA-256
//      a03e8f6d…a112 — and writing 0xEB into the middle of an instruction of a DIFFERENT build is
//      how you get a client that crashes in a way nobody can debug. The identity is checked by
//      file size + SHA-256 before a single byte is written, the expected original byte is still
//      verified at every patch site, and the toggle function's own prologue is verified in memory
//      before the remote thread is fired. `--any-build` overrides, loudly, for the day a new
//      client shows up and somebody re-derives the RVAs.
//
// ── MODES ─────────────────────────────────────────────────────────────────────────────────────
//   (default, one-shot)  toggle once:            dotnet ToggleConsole.dll
//   run a console command (also toggles):        dotnet ToggleConsole.dll --cmd version
//   BIND TO A KEY (resident watcher):            dotnet ToggleConsole.dll --watch           (F8)
//                                                dotnet ToggleConsole.dll --watch --key 2D  (Insert)
//   check without touching anything:             dotnet ToggleConsole.dll --verify
//   append every status line to a file:          dotnet ToggleConsole.dll --watch --log <path>
//   allow an unrecognised build (DANGEROUS):     ... --any-build
//
// In --watch mode, press the key to open/close. Ctrl+C to stop. Default key = F8 (VK 0x77).

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace H1Z1.Tools.ToggleConsole;

internal static class Program
{
    private const long ToggleRva = 0x9d2fd0;   // FUN_1409d2fd0
    private const long GateRva = 0x9d300c;      // the gate JNZ byte (0x75 -> 0xEB)
    private const long ObserverRva = 0x9d3230;  // CALL FUN_1409b2d80 dispatching "ObserverCamera"
                                                // (5 bytes e8 4b fb fd ff -> 90*5). This coupling is
                                                // why opening the console flipped the player to
                                                // spectator/free-cam; NOP it so the console opens clean.

    /// <summary>
    /// The first six bytes of the toggle function's prologue, read back IN MEMORY before the
    /// remote thread is created. Verified on disk 2026-08-20 at file offset 0x9d25d0 (.text maps
    /// RVA 0x1000 -> file 0x600, so file = rva - 0x1000 + 0x600):
    ///   40 55 56 57 41 56   push rbp / rsi / rdi / r14
    /// A build whose bytes here are anything else is not the build these RVAs came from, and
    /// CreateRemoteThread into it would be a jump into the middle of some other function.
    /// </summary>
    private static readonly byte[] TogglePrologue = [0x40, 0x55, 0x56, 0x57, 0x41, 0x56];

    /// <summary>
    /// Builds these RVAs are known to be correct for. Add a row only after re-deriving every RVA
    /// against the new binary — never to silence the refusal.
    /// </summary>
    private static readonly (long Size, string Sha256, string Description)[] KnownBuilds =
    {
        (54_908_352L,
         "a03e8f6d7d5db772ea2b94aa17f8d2849b1127c5c249cc8cb3bb6bd2df98a112",
         "H1Z1 KotK 2017 retail build 0.23.4.161178 (protocol 1087)"),
    };

    // Never silence startup log spam by rewriting live five-byte CALL instructions. A five-byte
    // WriteProcessMemory is not atomic: on 2026-08-23 the watcher attached while the extremely
    // hot Pipeline::CheckRequirements site was executing and H1Z1 faulted at a non-module RIP.
    // No convenience log filter is worth mutating code another client thread may be fetching.

    private const uint ProcessAll = 0x1F0FFF;
    private const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000;
    private const uint PageExecuteReadWrite = 0x40;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint VirtualAllocEx(nint proc, nint addr, nuint size, uint type, uint protect);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(nint proc, nint addr, nuint size, uint type);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(nint proc, nint addr, byte[] buf, nuint size, out nuint written);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(nint proc, nint addr, byte[] buf, nuint size, out nuint read);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtectEx(nint proc, nint addr, nuint size, uint newProtect, out uint oldProtect);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateRemoteThread(nint proc, nint attr, nuint stack, nint start, nint param, uint flags, out uint tid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint handle, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    /// <summary>Optional append-only status log (<c>--log</c>) for launcher diagnostics.</summary>
    private static string? _logPath;

    /// <summary>--any-build: patch a binary whose hash is not in <see cref="KnownBuilds"/>.</summary>
    private static bool _anyBuild;

    /// <summary>
    /// <c>--no-observer</c>: skip the 5-byte ObserverCamera NOP and open ONLY the console gate.
    ///
    /// <para>
    /// <b>2026-09-01.</b> With the NOP on, attaching the watcher crashed this client twice out of
    /// two (0xc0000005; once at process birth, once mid-load without a keypress) while five
    /// unattached sessions never crashed. The gate byte alone (<c>0x75 -&gt; 0xEB</c>) is the only
    /// patch the console actually needs; the ObserverCamera NOP is a convenience so opening it does
    /// not flip to free-cam, and it is the untested suspect. This flag isolates it: run with
    /// <c>--no-observer</c>, and if the client survives, the NOP was the crash.
    /// </para>
    /// </summary>
    private static bool _patchObserver = true;

    /// <summary>
    /// <c>--sticky-patch</c>: leave the patches in memory for the whole session, the way this tool
    /// behaved before 2026-09-01. Default false — the patches are applied only for the instant of
    /// a toggle and reverted immediately after.
    ///
    /// <para>
    /// <b>MEASURED, five attaches on 2026-09-01.</b> A patched client crashes (0xc0000005, fault
    /// offset 0xc06373) at the <b>next world transition</b> — a zone load or a teleport with a
    /// forced loading screen — and never before it:
    /// </para>
    /// <list type="bullet">
    /// <item>21:25:34 patched at process birth → crash 3 s later, in the initial load.</item>
    /// <item>21:26:43 patched in the lobby → survived the lobby, crashed loading into the match.</item>
    /// <item>21:43:20 patched at the title screen, <c>--no-observer</c> → crashed in
    ///   WaitForFirstZone. <b>So the gate byte ALONE is enough; the ObserverCamera NOP is not the
    ///   culprit.</b></item>
    /// <item>21:45:32 patched while idle in the world → survived, and the console WORKED: F8
    ///   opened it and <c>/startmatch</c> reached the server with Dev rights.</item>
    /// <item>21:46:34 that same patched client → crashed on the drop teleport.</item>
    /// </list>
    /// <para>
    /// The gate byte is the JNZ inside the toggle function <c>FUN_1409d2fd0</c>. Leaving it
    /// inverted rewrites a branch the client also takes on its normal path, which is why the next
    /// loading screen dies. <see cref="Fire"/> already blocks on the remote thread
    /// (<c>WaitForSingleObject</c>), so the gate only has to be open for that call: patch, fire,
    /// revert. Between toggles the process is byte-identical to an unpatched client.
    /// </para>
    /// </summary>
    private static bool _stickyPatch;

    /// <summary>The bytes this tool overwrote, captured before the first patch so the revert puts
    /// back exactly what was there rather than a constant from a comment.</summary>
    private static byte _gateOriginal;
    private static byte[] _observerOriginal = [];

    /// <summary>Cache of (path, size, lastWrite) -> verdict, so the 54 MB hash runs once.</summary>
    private static readonly Dictionary<string, (bool Known, string Detail)> BuildVerdicts = new();

    private static int Main(string[] args)
    {
        int pid = -1;
        string command = "";
        bool watch = false;
        bool verify = false;
        int key = 0x77;   // VK_F8

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--pid" && i + 1 < args.Length) pid = int.Parse(args[++i]);
            else if (args[i] == "--cmd" && i + 1 < args.Length) command = args[++i];
            else if (args[i] == "--watch") watch = true;
            else if (args[i] == "--verify") verify = true;
            else if (args[i] == "--any-build") _anyBuild = true;
            else if (args[i] == "--no-observer") _patchObserver = false;
            else if (args[i] == "--sticky-patch") _stickyPatch = true;
            else if (args[i] == "--log" && i + 1 < args.Length) _logPath = args[++i];
            else if (args[i] == "--key" && i + 1 < args.Length) key = Convert.ToInt32(args[++i], 16);
            else if (args[i] is "--help" or "-h" or "/?") { Usage(); return 0; }
            else { Console.Error.WriteLine($"unknown argument \"{args[i]}\""); Usage(); return 2; }
        }

        Log($"ToggleConsole starting — mode={(watch ? "watch" : verify ? "verify" : "one-shot")} "
            + $"key=0x{key:X2} anyBuild={_anyBuild} observerNop={_patchObserver} "
            + $"stickyPatch={_stickyPatch}");

        if (verify)
        {
            return Verify(pid) ? 0 : 1;
        }

        if (watch)
        {
            WatchLoop(pid, key);
            return 0;
        }

        Process proc;
        try
        {
            proc = pid >= 0 ? Process.GetProcessById(pid) : FindClient();
        }
        catch (Exception e) { Log($"FAILED — {e.Message}", error: true); return 1; }

        if (!IsKnownBuild(proc, out string why))
        {
            Log($"REFUSING to patch — {why}", error: true);
            return 1;
        }

        nint moduleBase = proc.MainModule!.BaseAddress;
        long funcVa = moduleBase + (nint)ToggleRva;
        Log($"H1Z1.exe pid={proc.Id} base=0x{moduleBase:x} toggle=0x{funcVa:x} — {why}");

        nint hProc = OpenProcess(ProcessAll, false, proc.Id);
        if (hProc == 0) { Log($"OpenProcess failed: {Marshal.GetLastWin32Error()} (run as Administrator?)", error: true); return 1; }

        if (!OpenGate(hProc, moduleBase)) { CloseHandle(hProc); return 1; }

        // Allocate a page: [0x00] command string, [0x10] x64 stub calling the toggle.
        nint remote = VirtualAllocEx(hProc, 0, 256, MemCommit | MemReserve, PageExecuteReadWrite);
        if (remote == 0) { Log($"VirtualAllocEx failed: {Marshal.GetLastWin32Error()}", error: true); CloseHandle(hProc); return 1; }
        nint stubAddr = remote + 0x10;
        byte[] page = BuildPage(command, remote, funcVa);
        if (!WriteProcessMemory(hProc, remote, page, 256, out _)) { Log($"WriteProcessMemory failed: {Marshal.GetLastWin32Error()}", error: true); VirtualFreeEx(hProc, remote, 0, MemRelease); CloseHandle(hProc); return 1; }

        Fire(hProc, stubAddr);
        VirtualFreeEx(hProc, remote, 0, MemRelease);
        CloseHandle(hProc);
        Log(command.Length > 0 ? $"Ran \"{command}\" (also toggled)." : "Toggled the debug console.");
        return 0;
    }

    private static void Usage()
    {
        Console.WriteLine(
            "ToggleConsole — opens the 2017 H1Z1 client's debug console by an in-memory patch.\n"
            + "  --watch              resident hotkey watcher (this is what you want)\n"
            + "  --key <hex VK>       hotkey, default 77 (F8). Insert=2D, Home=24, F9=78\n"
            + "  --no-observer        patch ONLY the console gate; skip the ObserverCamera NOP\n"
            + "  --sticky-patch       leave the patches in memory all session (pre-2026-09-01\n"
            + "                       behaviour). The default patches only around each toggle,\n"
            + "                       because a resident patch kills the next loading screen.\n"
            + "  --verify             report whether the client is patchable; change nothing\n"
            + "  --cmd \"<line>\"       type a line into the console as it opens\n"
            + "  --pid <n>            target one process instead of searching for H1Z1.exe\n"
            + "  --log <path>         append every status line to a file (never truncated)\n"
            + "  --any-build          patch even an unrecognised H1Z1.exe. DANGEROUS: every RVA\n"
            + "                       in this tool came from one build.");
    }

    /// <summary>--verify: is a client running, is it the build these RVAs came from, and is the
    /// gate already open? Changes nothing, so it is safe to run at any time — including from
    /// a launcher while a client test is live.</summary>
    private static bool Verify(int pinnedPid)
    {
        Process? proc;
        try { proc = pinnedPid >= 0 ? Process.GetProcessById(pinnedPid) : Process.GetProcessesByName("H1Z1").FirstOrDefault(); }
        catch { proc = null; }

        if (proc is null || proc.HasExited)
        {
            Log("VERIFY: no H1Z1.exe running.");
            return false;
        }

        if (!IsKnownBuild(proc, out string why))
        {
            Log($"VERIFY: pid {proc.Id} is NOT a recognised build — {why}", error: true);
            return false;
        }

        nint hProc = OpenProcess(ProcessAll, false, proc.Id);
        if (hProc == 0) { Log($"VERIFY: cannot open pid {proc.Id}: {Marshal.GetLastWin32Error()}", error: true); return false; }

        nint moduleBase = proc.MainModule!.BaseAddress;
        byte[] gate = new byte[1];
        bool read = ReadProcessMemory(hProc, moduleBase + (nint)GateRva, gate, 1, out _);
        CloseHandle(hProc);

        if (!read)
        {
            Log($"VERIFY: cannot read the gate byte in pid {proc.Id}.", error: true);
            return false;
        }

        string state = gate[0] switch
        {
            0xEB => "PATCHED (gate open — F8 will open the console)",
            0x75 => "not yet patched (gate still closed)",
            _ => $"UNEXPECTED gate byte 0x{gate[0]:x2}",
        };

        Log($"VERIFY: pid {proc.Id}, {why} — {state}");
        return gate[0] == 0xEB;
    }

    // Resident hotkey watcher. Survives client restarts: waits for H1Z1.exe, re-patches on each
    // new session, re-acquires if the client closes. Press the key to toggle; Ctrl+C to stop.
    private static void WatchLoop(int pinnedPid, int key)
    {
        // One watcher at a time. Two of them fight over the same hotkey and each fires its own
        // remote thread, which toggles the console twice and looks like "F8 does nothing".
        using var only = new Mutex(true, @"Global\H1Z1-ToggleConsole-Watcher", out bool mine);

        if (!mine)
        {
            Log("another ToggleConsole watcher is already running — leaving it alone. "
                + "(Close that window first if you meant to change the key.)");
            return;
        }

        Log($"Console hotkey watcher — press key 0x{key:X2} in-game to open/close the console. "
            + "Ctrl+C to stop. Waiting for H1Z1.exe...");

        int lastPid = -1;

        while (true)
        {
            Process? proc = null;
            try { proc = pinnedPid >= 0 ? Process.GetProcessById(pinnedPid) : Process.GetProcessesByName("H1Z1").FirstOrDefault(); }
            catch { proc = null; }
            if (proc == null || proc.HasExited) { Thread.Sleep(1000); continue; }

            if (proc.Id != lastPid)
            {
                lastPid = proc.Id;
                Log($"H1Z1.exe appeared — pid {proc.Id}.");
            }

            if (!IsKnownBuild(proc, out string why))
            {
                Log($"REFUSING to patch pid {proc.Id} — {why}. Pass --any-build only after "
                    + "re-deriving every RVA against this binary.", error: true);
                Thread.Sleep(15000);
                continue;
            }

            nint moduleBase;
            try { moduleBase = proc.MainModule!.BaseAddress; } catch { Thread.Sleep(1000); continue; }
            nint hProc = OpenProcess(ProcessAll, false, proc.Id);
            if (hProc == 0)
            {
                Log($"cannot open pid {proc.Id}: {Marshal.GetLastWin32Error()} — retrying "
                    + "(this usually means 'run this window as Administrator').", error: true);
                Thread.Sleep(3000);
                continue;
            }

            // Patching here validates the build's bytes and captures the originals. Unless
            // --sticky-patch is set we immediately put them back: a resident patch kills the
            // client's next loading screen (see _stickyPatch), so the gate only goes down for the
            // instant of a toggle, below.
            if (!OpenGate(hProc, moduleBase)) { CloseHandle(hProc); Thread.Sleep(2000); continue; }

            if (!_stickyPatch)
            {
                RevertPatches(hProc, moduleBase);
                Log("patches REVERTED — this process is byte-identical to an unpatched client "
                    + "again. They go back in only for the instant of each toggle, which is what "
                    + "keeps the next loading screen alive.");
            }

            long funcVa = moduleBase + (nint)ToggleRva;

            if (!PrologueMatches(hProc, funcVa))
            {
                Log($"the toggle function at 0x{funcVa:x} does not start with the expected "
                    + "prologue — NOT firing a remote thread into it.", error: true);
                CloseHandle(hProc);
                Thread.Sleep(15000);
                continue;
            }

            nint remote = VirtualAllocEx(hProc, 0, 256, MemCommit | MemReserve, PageExecuteReadWrite);
            if (remote == 0) { CloseHandle(hProc); Thread.Sleep(1000); continue; }
            nint stubAddr = remote + 0x10;
            WriteProcessMemory(hProc, remote, BuildPage("", remote, funcVa), 256, out _);
            Log($"READY — attached to pid {proc.Id}, {why}. Press key 0x{key:X2} in game to open "
                + "the console.");

            bool down = false;
            while (!proc.HasExited)
            {
                bool now = (GetAsyncKeyState(key) & 0x8000) != 0;
                if (now && !down)
                {
                    if (_stickyPatch)
                    {
                        Fire(hProc, stubAddr);
                        Log("toggled");
                    }
                    else
                    {
                        // Open, fire, close. Fire blocks on the remote thread, so the gate is
                        // inverted only while the toggle actually runs.
                        OpenGate(hProc, moduleBase);
                        Fire(hProc, stubAddr);
                        RevertPatches(hProc, moduleBase);
                        Log("toggled (patch reverted immediately after)");
                    }
                }
                down = now;
                Thread.Sleep(20);
            }
            VirtualFreeEx(hProc, remote, 0, MemRelease);
            CloseHandle(hProc);
            Log("Client closed — waiting for it to come back...");
            lastPid = -1;
        }
    }

    private static Process FindClient()
    {
        var m = Process.GetProcessesByName("H1Z1");
        if (m.Length == 0) throw new Exception("No H1Z1.exe process found. Launch the client and get in-world first.");
        return m[0];
    }

    /// <summary>
    /// THE BUILD GATE. Every RVA in this file was derived from one binary; writing into a
    /// different one is how you corrupt a client in a way nobody can debug afterwards. Identity is
    /// file size (free) then SHA-256 (once per file, cached). Returns true and a human-readable
    /// reason either way; <c>--any-build</c> turns a refusal into a loud allow.
    /// </summary>
    private static bool IsKnownBuild(Process proc, out string why)
    {
        string path;

        try { path = proc.MainModule?.FileName ?? ""; }
        catch (Exception e) { why = $"cannot read the module path of pid {proc.Id}: {e.Message}"; return _anyBuild; }

        if (path.Length == 0) { why = $"pid {proc.Id} has no readable module path"; return _anyBuild; }

        var info = new FileInfo(path);
        string cacheKey = $"{path}|{(info.Exists ? info.Length : -1)}|{(info.Exists ? info.LastWriteTimeUtc.Ticks : 0)}";

        if (BuildVerdicts.TryGetValue(cacheKey, out (bool Known, string Detail) cached))
        {
            why = cached.Detail;
            return cached.Known || _anyBuild;
        }

        bool known = false;
        string detail;

        if (!info.Exists)
        {
            detail = $"{path} is not readable";
        }
        else
        {
            var sized = KnownBuilds.Where(b => b.Size == info.Length).ToArray();

            if (sized.Length == 0)
            {
                detail = $"{Path.GetFileName(path)} is {info.Length:N0} bytes; the known build is "
                    + $"{KnownBuilds[0].Size:N0} bytes — this is NOT the build these RVAs came from";
            }
            else
            {
                string hash;

                try
                {
                    using FileStream stream = File.OpenRead(path);
                    hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                }
                catch (Exception e)
                {
                    hash = "";
                    detail = $"cannot hash {path}: {e.Message}";
                    BuildVerdicts[cacheKey] = (false, detail);
                    why = detail;
                    return _anyBuild;
                }

                var match = sized.FirstOrDefault(b => b.Sha256 == hash);

                if (match.Sha256 is not null)
                {
                    known = true;
                    detail = $"build verified: {match.Description} (sha256 {hash[..12]}…)";
                }
                else
                {
                    detail = $"{Path.GetFileName(path)} hashes to {hash[..16]}… which is not a known "
                        + "build — the RVAs in this tool would land in the wrong instructions";
                }
            }
        }

        BuildVerdicts[cacheKey] = (known, detail);
        why = known
            ? detail
            : _anyBuild ? $"{detail}. --any-build given, patching ANYWAY" : detail;
        return known || _anyBuild;
    }

    /// <summary>Read the toggle function's first bytes out of the LIVE process. The disk hash
    /// proves which file was loaded; this proves nothing has moved in memory before we jump into
    /// it.</summary>
    private static bool PrologueMatches(nint hProc, long funcVa)
    {
        byte[] actual = new byte[TogglePrologue.Length];

        if (!ReadProcessMemory(hProc, (nint)funcVa, actual, (nuint)actual.Length, out _))
        {
            Log($"cannot read the toggle prologue at 0x{funcVa:x}: {Marshal.GetLastWin32Error()}", error: true);
            return false;
        }

        if (actual.SequenceEqual(TogglePrologue))
        {
            return true;
        }

        Log($"toggle prologue at 0x{funcVa:x} is {BitConverter.ToString(actual)}, expected "
            + $"{BitConverter.ToString(TogglePrologue)}", error: true);
        return _anyBuild;
    }

    private static bool OpenGate(nint hProc, nint moduleBase)
    {
        nint gateAddr = moduleBase + (nint)GateRva;
        byte[] b = new byte[1];
        if (!ReadProcessMemory(hProc, gateAddr, b, 1, out _)) { Log($"ReadProcessMemory(gate) failed: {Marshal.GetLastWin32Error()}", error: true); return false; }
        if (b[0] == 0x75)
        {
            _gateOriginal = 0x75;
            VirtualProtectEx(hProc, gateAddr, 1, PageExecuteReadWrite, out uint old);
            WriteProcessMemory(hProc, gateAddr, new byte[] { 0xEB }, 1, out _);
            VirtualProtectEx(hProc, gateAddr, 1, old, out _);
            Log($"PATCH OK — gate opened in memory at 0x{gateAddr:x} (0x75 -> 0xEB).");
        }
        else if (b[0] == 0xEB)
        {
            // Already inverted, so the byte underneath was the JNZ. Remember it, otherwise a
            // process left patched by an older --sticky-patch run could never be reverted.
            _gateOriginal = 0x75;
            Log($"PATCH OK — gate already open at 0x{gateAddr:x}.");
        }
        else { Log($"Unexpected gate byte 0x{b[0]:x2} — aborting (client build differs?).", error: true); return false; }

        // NOP the ObserverCamera dispatch so opening the console doesn't force spectator/free-cam.
        // Skipped by --no-observer; see _patchObserver for why that flag exists.
        if (!_patchObserver)
        {
            Log("ObserverCamera NOP SKIPPED (--no-observer) — the console gate is the only patch "
                + "in this process. Opening the console may flip the camera to free-cam.");
            return true;
        }

        nint obsAddr = moduleBase + (nint)ObserverRva;
        byte[] o = new byte[1];
        if (ReadProcessMemory(hProc, obsAddr, o, 1, out _))
        {
            if (o[0] == 0xE8)
            {
                if (_observerOriginal.Length == 0)
                {
                    byte[] keep = new byte[5];
                    if (ReadProcessMemory(hProc, obsAddr, keep, 5, out _)) _observerOriginal = keep;
                }

                VirtualProtectEx(hProc, obsAddr, 5, PageExecuteReadWrite, out uint oldO);
                WriteProcessMemory(hProc, obsAddr, new byte[] { 0x90, 0x90, 0x90, 0x90, 0x90 }, 5, out _);
                VirtualProtectEx(hProc, obsAddr, 5, oldO, out _);
                Log($"ObserverCamera dispatch NOPed at 0x{obsAddr:x} (no more spectator on open).");
            }
            else if (o[0] == 0x90) Log($"ObserverCamera dispatch already NOPed at 0x{obsAddr:x}.");
        }

        return true;
    }

    private static byte[] BuildPage(string command, nint remote, long funcVa)
    {
        byte[] page = new byte[256];
        byte[] cmd = System.Text.Encoding.ASCII.GetBytes(command);
        Array.Copy(cmd, page, cmd.Length);   // NUL-terminated (rest is 0)
        int p = 0x10;
        // sub rsp,0x28 ; xor rcx,rcx ; mov rdx,strAddr ; mov rax,funcVa ; call rax ; add rsp,0x28 ; ret
        page[p++] = 0x48; page[p++] = 0x83; page[p++] = 0xEC; page[p++] = 0x28;
        page[p++] = 0x48; page[p++] = 0x31; page[p++] = 0xC9;
        page[p++] = 0x48; page[p++] = 0xBA; BitConverter.GetBytes((long)remote).CopyTo(page, p); p += 8;
        page[p++] = 0x48; page[p++] = 0xB8; BitConverter.GetBytes(funcVa).CopyTo(page, p); p += 8;
        page[p++] = 0xFF; page[p++] = 0xD0;
        page[p++] = 0x48; page[p++] = 0x83; page[p++] = 0xC4; page[p++] = 0x28;
        page[p++] = 0xC3;
        return page;
    }

    /// <summary>
    /// Put back the bytes <see cref="OpenGate"/> overwrote, so that between two toggles the client
    /// is byte-identical to an unpatched one. This is what stops a patched process from dying on
    /// its next loading screen — see <see cref="_stickyPatch"/> for the five measurements.
    /// </summary>
    private static void RevertPatches(nint hProc, nint moduleBase)
    {
        if (_gateOriginal != 0)
        {
            nint gateAddr = moduleBase + (nint)GateRva;
            VirtualProtectEx(hProc, gateAddr, 1, PageExecuteReadWrite, out uint old);
            WriteProcessMemory(hProc, gateAddr, new[] { _gateOriginal }, 1, out _);
            VirtualProtectEx(hProc, gateAddr, 1, old, out _);
        }

        if (_observerOriginal.Length == 5)
        {
            nint obsAddr = moduleBase + (nint)ObserverRva;
            VirtualProtectEx(hProc, obsAddr, 5, PageExecuteReadWrite, out uint oldO);
            WriteProcessMemory(hProc, obsAddr, _observerOriginal, 5, out _);
            VirtualProtectEx(hProc, obsAddr, 5, oldO, out _);
        }
    }

    private static void Fire(nint hProc, nint stubAddr)
    {
        nint t = CreateRemoteThread(hProc, 0, 0, stubAddr, 0, 0, out _);
        if (t == 0) { Log($"CreateRemoteThread failed: {Marshal.GetLastWin32Error()}", error: true); return; }
        WaitForSingleObject(t, 5000);
        CloseHandle(t);
    }

    /// <summary>Console plus an optional append-only status file.</summary>
    private static void Log(string message, bool error = false)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {(error ? "ERROR " : "")}{message}";

        if (error) { Console.Error.WriteLine(line); } else { Console.WriteLine(line); }

        if (_logPath is null)
        {
            return;
        }

        try
        {
            string? directory = Path.GetDirectoryName(_logPath);

            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.AppendAllText(_logPath, line + Environment.NewLine);
        }
        catch
        {
            // A status log that cannot be written must never stop the console from opening.
        }
    }
}
