using System.Runtime.InteropServices;

namespace CuePlayer;

/// <summary>
/// Keeps Windows from slowing the player down (0.1.0.73). Windows power throttling (EcoQoS) moves a program that is not in front,
/// minimised or covered by another window onto the efficiency cores and ignores its 1 ms timer - the player is exactly that
/// program during a show. Measured 2026-12-29 on the i9 with throttling forced on (receiver side, OMT):
///   2160p50: CPU 149 -> 338 %, longest gap between two pictures 22 -> 32 ms; 1080i MXF: CPU 78 -> 197 %, 23 -> 29 ms.
/// Same opt-out as in FastVideo, FastAudio, FastIntercom and Prompter3.
/// </summary>
internal static class ProcessTuning
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState { public uint Version, ControlMask, StateMask; }

    private const int ProcessPowerThrottling = 4;   // PROCESS_INFORMATION_CLASS
    private const uint ExecutionSpeed = 0x1, IgnoreTimerResolution = 0x4;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PowerThrottlingState info, int size);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();

    /// <summary>Full speed and exact timers for the whole program, whatever its window does. Windows 10 does not know the timer part
    /// (it always honours the timer): then only the speed part.</summary>
    public static void Apply()
    {
        try
        {
            bool ok = Set(ExecutionSpeed | IgnoreTimerResolution) || Set(ExecutionSpeed);
            Log.Write($"power throttling off: {ok}" + (ok ? "" : $" (error {Marshal.GetLastWin32Error()})"));
        }
        catch (Exception e) { Log.Write("power throttling: " + e.Message); }
    }

    private static bool Set(uint what)
    {
        // named in the control mask, not set in the state mask = switched off
        var s = new PowerThrottlingState { Version = 1, ControlMask = what, StateMask = 0 };
        return SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref s, Marshal.SizeOf<PowerThrottlingState>());
    }
}
