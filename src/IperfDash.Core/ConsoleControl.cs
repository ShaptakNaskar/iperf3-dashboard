using System.Diagnostics;
using System.Runtime.InteropServices;

namespace IperfDash;

/// <summary>
/// Stops a console program the way pressing Ctrl+C in its window would.
///
/// Windows builds of iperf3 are usually Cygwin programs. Cygwin ignores the usual
/// GenerateConsoleCtrlEvent signal for processes it doesn't consider attached to a terminal, but it does act on a
/// Ctrl+C <i>key press</i> read from console input. So the child gets its own (hidden) console and we type
/// Ctrl+C into it; iperf3 then exits cleanly, prints its summary, and the server frees the port immediately.
///
/// A process can only attach to one console. Apps that already own a console (the TUI) delegate to a short-lived
/// helper copy of themselves started with <c>--send-ctrl-c &lt;pid&gt;</c>; see <see cref="HelperMain"/>.
///
/// On Linux and macOS none of that is needed: iperf3 gets SIGINT (what Ctrl+C sends), then SIGTERM.
/// </summary>
public static class ConsoleControl
{
    public const string HelperFlag = "--send-ctrl-c";

    public static Action<string>? Trace { get; set; }

    /// <summary>Gracefully stops <paramref name="p"/>, falling back to terminating it.</summary>
    public static async Task StopAsync(Process p)
    {
        if (p.HasExited) return;
        if (!OperatingSystem.IsWindows())
        {
            await Task.Run(() => StopUnix(p));
        }
        else if (OwnsConsole() && Environment.ProcessPath is { } self)
        {
            Trace?.Invoke("delegating Ctrl+C to helper process");
            try
            {
                using var helper = Process.Start(new ProcessStartInfo(self, $"{HelperFlag} {p.Id}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                if (helper != null) await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (Exception ex) { Trace?.Invoke($"helper failed: {ex.Message}"); }
        }
        else
        {
            await Task.Run(() => StopFromHere(p));
        }

        if (!p.HasExited)
        {
            Trace?.Invoke("graceful stop failed; terminating");
            try { p.Kill(entireProcessTree: true); } catch { }
        }
    }

    /// <summary>Entry point for the helper process: <c>app --send-ctrl-c PID</c>. Returns an exit code.</summary>
    public static int HelperMain(string pidText)
    {
        if (!int.TryParse(pidText, out int pid) || !OperatingSystem.IsWindows()) return 2;
        FreeConsole(); // drop the helper's own (hidden) console so it can attach to the target's
        try
        {
            using var p = Process.GetProcessById(pid);
            StopFromHere(p);
            return p.HasExited ? 0 : 1;
        }
        catch (ArgumentException) { return 0; } // already gone
    }

    /// <summary>Tries, in order: typed Ctrl+C, Ctrl+C event, closing the console window.</summary>
    static void StopFromHere(Process p)
    {
        if (TypeCtrlC(p, 5000)) { Trace?.Invoke("stopped by typed Ctrl+C"); return; }
        if (p.HasExited) return;
        if (SendCtrlCEvent(p, 3000)) { Trace?.Invoke("stopped by Ctrl+C event"); return; }
        if (p.HasExited) return;
        if (CloseWindow(p, 5000)) Trace?.Invoke("stopped by closing its console");
    }

    static bool OwnsConsole() => GetConsoleWindow() != IntPtr.Zero || GetConsoleMode(GetStdHandle(-11), out _);

    /// <summary>Children inherit "ignore Ctrl+C"; make sure we don't pass that on.</summary>
    public static void AllowCtrlCInChildren()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (Gate) SetConsoleCtrlHandler(IntPtr.Zero, false);
    }

    // ---- Linux / macOS ------------------------------------------------------------------------

    /// <summary>SIGINT (like Ctrl+C: iperf3 prints its summary and tells the server), then SIGTERM.</summary>
    static void StopUnix(Process p)
    {
        if (Signal(p.Id, "INT") && p.WaitForExit(8000)) { Trace?.Invoke("stopped by SIGINT"); return; }
        if (p.HasExited) return;
        if (Signal(p.Id, "TERM") && p.WaitForExit(3000)) Trace?.Invoke("stopped by SIGTERM");
    }

    /// <summary>Sends a signal with the system's <c>kill</c> command (no native interop needed).</summary>
    internal static bool Signal(int pid, string name)
    {
        try
        {
            using var k = Process.Start(new ProcessStartInfo("kill", ["-s", name, pid.ToString()])
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            });
            if (k == null) return false;
            k.StandardError.ReadToEnd();
            return k.WaitForExit(3000) && k.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Trace?.Invoke($"kill -{name} {pid} failed: {ex.Message}");
            return false;
        }
    }

    // ---- Win32 ------------------------------------------------------------------------------

    static readonly object Gate = new();

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AttachConsole(uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint group);
    [DllImport("kernel32.dll")] static extern IntPtr GetConsoleWindow();
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll")] static extern bool GetConsoleMode(IntPtr h, out uint mode);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteConsoleInputW(IntPtr h, KeyInput[] records, uint count, out uint written);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    [StructLayout(LayoutKind.Explicit, Size = 20)]
    struct KeyInput
    {
        [FieldOffset(0)] public ushort EventType;
        [FieldOffset(4)] public int KeyDown;
        [FieldOffset(8)] public ushort RepeatCount;
        [FieldOffset(10)] public ushort VirtualKey;
        [FieldOffset(12)] public ushort ScanCode;
        [FieldOffset(14)] public char Char;
        [FieldOffset(16)] public uint ControlKeys;
    }

    static bool TypeCtrlC(Process p, int waitMs)
    {
        lock (Gate)
        {
            if (!AttachConsole((uint)p.Id)) { Trace?.Invoke($"AttachConsole failed ({Marshal.GetLastWin32Error()})"); return false; }
            SetConsoleCtrlHandler(IntPtr.Zero, true); // in case the key press is turned into a signal, ignore it here
            try
            {
                var conin = CreateFileW("CONIN$", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (conin == new IntPtr(-1)) return false;
                try
                {
                    var down = new KeyInput
                    {
                        EventType = 1, KeyDown = 1, RepeatCount = 1, VirtualKey = 0x43, ScanCode = 0x2E,
                        Char = '\x03', ControlKeys = 0x0008, // LEFT_CTRL_PRESSED
                    };
                    var up = down with { KeyDown = 0 };
                    if (!WriteConsoleInputW(conin, [down, up], 2, out _)) return false;
                }
                finally { CloseHandle(conin); }
                return p.WaitForExit(waitMs);
            }
            finally
            {
                FreeConsole();
                SetConsoleCtrlHandler(IntPtr.Zero, false);
            }
        }
    }

    static bool SendCtrlCEvent(Process p, int waitMs)
    {
        lock (Gate)
        {
            if (!AttachConsole((uint)p.Id)) return false;
            SetConsoleCtrlHandler(IntPtr.Zero, true);
            try
            {
                return GenerateConsoleCtrlEvent(0, 0) && p.WaitForExit(waitMs);
            }
            finally
            {
                FreeConsole();
                SetConsoleCtrlHandler(IntPtr.Zero, false);
            }
        }
    }

    static bool CloseWindow(Process p, int waitMs)
    {
        IntPtr hwnd;
        lock (Gate)
        {
            if (!AttachConsole((uint)p.Id)) return false;
            hwnd = GetConsoleWindow();
            FreeConsole();
        }
        if (hwnd == IntPtr.Zero) return false;
        PostMessage(hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
        return p.WaitForExit(waitMs);
    }
}

/// <summary>
/// Kills child processes if this app exits unexpectedly, so no test is left running unattended. On Windows a job
/// object does it even if the app crashes; elsewhere children are signalled when the app exits or receives
/// SIGTERM/SIGHUP (closing the terminal also sends SIGHUP to iperf3 directly).
/// </summary>
public static class ChildJob
{
    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters { public ulong R, W, O, RB, WB, OB; }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attrs, string? name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int cls, ref ExtendedLimits info, int size);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    static readonly Lazy<IntPtr> Job = new(() =>
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        var info = new ExtendedLimits { Basic = { LimitFlags = 0x2000 } }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        SetInformationJobObject(job, 9, ref info, Marshal.SizeOf<ExtendedLimits>());
        return job;
    });

    public static void Add(Process p)
    {
        if (OperatingSystem.IsWindows())
        {
            try { AssignProcessToJobObject(Job.Value, p.Handle); } catch { }
            return;
        }
        lock (Children)
        {
            Children.RemoveAll(Gone);
            Children.Add(p);
            if (_hooks == null)
            {
                AppDomain.CurrentDomain.ProcessExit += (_, _) => TerminateChildren();
                _hooks =
                [
                    PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => TerminateChildren()),
                    PosixSignalRegistration.Create(PosixSignal.SIGHUP, _ => TerminateChildren()),
                ];
            }
        }
    }

    static readonly List<Process> Children = [];
    static PosixSignalRegistration[]? _hooks;

    /// <summary>Exited, or already disposed by its owner.</summary>
    static bool Gone(Process p)
    {
        try { return p.HasExited; }
        catch (Exception) { return true; }
    }

    static void TerminateChildren()
    {
        lock (Children)
        {
            foreach (var c in Children)
            {
                if (!Gone(c)) ConsoleControl.Signal(c.Id, "TERM");
            }
            Children.Clear();
        }
    }
}
