using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CuePlayer;

/// <summary>
/// Writes a line to the log when native code (FFmpeg, libvmx, OMT, NDI, a GPU driver ...) hits an access violation or a similar
/// hardware exception - BEFORE Windows shows its "Exception Processing Message 0xc0000005" box (Peter's NUC, 0.1.0.61: the box came
/// in the middle of playing, the log said nothing). Gives the DLL, the offset in it and the thread, so the culprit can be found.
/// An unhandled-exception filter: Windows calls it only when an exception is NOT handled anywhere (the process is about to end) -
/// no cost while playing, exceptions a DLL catches itself are not seen. After the log line .NET's own filter runs as before.
/// (A vectored handler was tried first: it also saw .NET's own null references and broke them - the process ended.)
/// </summary>
internal static unsafe class CrashLog
{
    private const uint AccessViolation = 0xC0000005, IllegalInstruction = 0xC000001D, PrivInstruction = 0xC0000096,
        InPageError = 0xC0000006, IntDivideByZero = 0xC0000094, StackOverflow = 0xC00000FD;
    private static int _logged;
    private static IntPtr _previous;   // .NET's own filter: called after ours, so its crash handling stays as it was

    [StructLayout(LayoutKind.Sequential)]
    private struct ExceptionRecord
    {
        public uint Code, Flags;
        public ExceptionRecord* Inner;
        public IntPtr Address;
        public uint NumberParameters;
        public fixed ulong Information[15];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExceptionPointers { public ExceptionRecord* Record; public IntPtr Context; }

    [DllImport("kernel32.dll")] private static extern IntPtr SetUnhandledExceptionFilter(delegate* unmanaged<ExceptionPointers*, int> filter);
    [DllImport("kernel32.dll")] private static extern int GetModuleHandleExW(uint flags, IntPtr address, out IntPtr module);
    [DllImport("kernel32.dll")] private static extern uint GetModuleFileNameW(IntPtr module, char* name, uint size);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    /// <summary>
    /// At start (pool thread): crashes of this program that .NET reported to the Windows event log (".NET Runtime" 1023 / 1026,
    /// "Application Error" 1000) since the last check are copied into our log - with the stack, i.e. which code crashed.
    /// .NET ends a process with a native access violation by fail-fast: no filter or handler of ours runs, only the event log has it
    /// (measured 2026-12-05). The first check looks back 14 days. Stamp file: C:\ProgramData\CuePlayer\crashcheck.txt.
    /// </summary>
    public static void ReportEarlierCrashes()
    {
        Task.Run(() =>
        {
            try
            {
                string stampFile = Path.Combine(ShowStore.Folder, "crashcheck.txt");
                var since = File.Exists(stampFile) && DateTime.TryParse(File.ReadAllText(stampFile), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t : DateTime.Now.AddDays(-14);
                var now = DateTime.Now;
                string ms = ((long)(now - since).TotalMilliseconds).ToString();
                var query = new System.Diagnostics.Eventing.Reader.EventLogQuery("Application", System.Diagnostics.Eventing.Reader.PathType.LogName,
                    $"*[System[(Provider[@Name='.NET Runtime'] and (EventID=1023 or EventID=1026)) or (Provider[@Name='Application Error'] and EventID=1000)] and System[TimeCreated[timediff(@SystemTime) <= {ms}]]]");
                query.ReverseDirection = true;   // newest first
                using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(query);
                int n = 0;
                for (var e = reader.ReadEvent(); e != null && n < 5; e = reader.ReadEvent())
                {
                    using (e)
                    {
                        string text = e.FormatDescription() ?? "";
                        if (!text.Contains("fastvideo-media-player.exe", StringComparison.OrdinalIgnoreCase) && !text.Contains("fastvideo-player.exe", StringComparison.OrdinalIgnoreCase) && !text.Contains("CuePlayer.exe", StringComparison.OrdinalIgnoreCase)) continue;   // names before 0.1.0.75
                        n++;
                        Log.Write($"EARLIER CRASH found in the Windows event log ({e.TimeCreated:yyyy-MM-dd HH:mm:ss}, {e.ProviderName} {e.Id}):{Environment.NewLine}{text.Trim()}");
                    }
                }
                File.WriteAllText(stampFile, now.ToString("o", System.Globalization.CultureInfo.InvariantCulture));
            }
            catch (Exception ex) { Log.Write("event log check failed: " + ex.Message); }
        });
    }

    public static void Install()
    {
        try { _previous = SetUnhandledExceptionFilter(&Handler); }
        catch (Exception e) { Log.Write("crash logger not installed: " + e.Message); }
    }

    private static int Next(ExceptionPointers* p) => _previous != IntPtr.Zero ? ((delegate* unmanaged<ExceptionPointers*, int>)_previous)(p) : 0;

    [UnmanagedCallersOnly]
    private static int Handler(ExceptionPointers* p)
    {
        try
        {
            var r = p->Record;
            uint code = r->Code;
            if (code is not (AccessViolation or IllegalInstruction or PrivInstruction or InPageError or IntDivideByZero or StackOverflow)) return Next(p);
            string module = "?";
            long offset = (long)r->Address;
            // GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | UNCHANGED_REFCOUNT
            if (GetModuleHandleExW(0x4 | 0x2, r->Address, out var mod) != 0)
            {
                char* buf = stackalloc char[520];
                uint n = GetModuleFileNameW(mod, buf, 520);
                module = n > 0 ? Path.GetFileName(new string(buf, 0, (int)n)) : "?";
                offset = (long)r->Address - (long)mod;
            }
            // else: not inside a DLL (generated code) - logged with the bare address
            if (Interlocked.Increment(ref _logged) > 1) return Next(p);

            string what = code == AccessViolation && r->NumberParameters >= 2
                ? $" ({(r->Information[0] == 0 ? "read" : r->Information[0] == 1 ? "write" : "execute")} at 0x{r->Information[1]:X})" : "";
            string thread = Thread.CurrentThread.Name ?? $"native {GetCurrentThreadId()}";
            Log.Write($"NATIVE EXCEPTION 0x{code:X8} in {module}+0x{offset:X}{what}, thread '{thread}' - if Windows shows a system error box now, this is the cause");
            Log.Write("the program ends now (crash)");
        }
        catch { }
        return Next(p);   // then as before (.NET / Windows)
    }
}
