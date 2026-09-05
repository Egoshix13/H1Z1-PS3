using System.Diagnostics;
using System.Runtime.InteropServices;

// Read-only sampling of a fixed list of game controls, only while the exact requested client
// is foreground. No hooks, input injection, memory patches or general text/key recording.
if (args.Length != 3 || !int.TryParse(args[2], out int seconds) || seconds is < 1 or > 3600)
{
    Console.Error.WriteLine("Usage: SwapInputTrace <absolute-client-exe> <new-output-file> <seconds, 1..3600>");
    return 2;
}
string clientPath = Path.GetFullPath(args[0]);
using var output = new StreamWriter(new FileStream(args[1], FileMode.CreateNew, FileAccess.Write, FileShare.Read))
    { AutoFlush = true };
void Record(string message) => output.WriteLine($"utc={DateTime.UtcNow:O} tick={Environment.TickCount64} {message}");
int[] keys = [0x31, 0x32, 0x33, 0x34, 0x02];
string[] names = ["1", "2", "3", "4", "RMB"];
bool[] held = new bool[keys.Length];
uint trackedPid = 0;
long deadline = Environment.TickCount64 + seconds * 1000L;
long nextLookup = 0;
bool focused = false;
long desktopMissingSince = 0;
long nextHealth = 0;
Record($"start path={clientPath} durationSeconds={seconds} keys=1,2,3,4,RMB pollingMs=4");
try
{
    while (Environment.TickCount64 < deadline)
    {
        long now = Environment.TickCount64;
        if (now >= nextLookup)
        {
            trackedPid = 0;
            foreach (Process process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(clientPath)))
            {
                using (process)
                {
                    try
                    {
                        if (string.Equals(process.MainModule?.FileName, clientPath, StringComparison.OrdinalIgnoreCase))
                            trackedPid = (uint)process.Id;
                    }
                    catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                }
            }
            nextLookup = now + 1000;
        }
        nint foregroundWindow = Native.GetForegroundWindow();
        Native.GetWindowThreadProcessId(foregroundWindow, out uint foregroundPid);
        if (foregroundWindow == 0)
        {
            if (desktopMissingSince == 0) desktopMissingSince = now;
            if (now - desktopMissingSince >= 2000)
            {
                Record("ERROR no foreground desktop visible for 2s; input observation unavailable (isolated desktop or desktop transition)");
                return 3;
            }
        }
        else desktopMissingSince = 0;
        if (now >= nextHealth)
        {
            Record($"health targetPid={trackedPid} foregroundPid={foregroundPid} desktopVisible={foregroundWindow != 0}");
            nextHealth = now + 10000;
        }
        bool active = trackedPid != 0 && foregroundPid == trackedPid;
        if (active != focused)
        {
            focused = active;
            Record($"focus={active} targetPid={trackedPid}");
            // A key held on entry is an initial state, never a new press.
            for (int i = 0; i < keys.Length; i++)
            {
                held[i] = active && (Native.GetAsyncKeyState(keys[i]) & 0x8000) != 0;
                if (held[i]) Record($"initial-held={names[i]}");
            }
        }
        if (active)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                bool down = (Native.GetAsyncKeyState(keys[i]) & 0x8000) != 0;
                if (down == held[i]) continue;
                held[i] = down;
                Record($"key={names[i]} state={(down ? "down" : "up")}");
            }
        }
        Thread.Sleep(4);
    }
}
finally { Record("stop"); }
return 0;

internal static class Native
{
    [DllImport("user32.dll")] internal static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint window, out uint processId);
}
