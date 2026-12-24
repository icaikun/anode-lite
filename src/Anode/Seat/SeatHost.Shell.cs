using System.Diagnostics;
using System.Runtime.InteropServices;
using Anode.Core.Util;

namespace Anode.Seat;

internal static partial class SeatHost
{
    private const uint Synchronize = 0x00100000;
    private const int ShellReadyMaxMs = 10_000;
    // Set once the first wait finished (ready or timed out); the wait is attempted once per host, never per launch.
    private static int _shellReady;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenEvent(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    /// <summary>
    /// Waits, once per seat host, until Explorer has signalled that the desktop is ready ("msgina: ShellReadyEvent", in
    /// this session's namespace) and the taskbar exists, at most <see cref="ShellReadyMaxMs"/>. Without a readable event the
    /// taskbar alone is the signal. Never blocks a later launch, and a timeout only logs: the launch then proceeds as before.
    /// Returns false only when the request was cancelled first; the wait then runs again for the next launch.
    /// </summary>
    internal static bool WaitForShellOnce(CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested) return false;
        if (Volatile.Read(ref _shellReady) == 1) return true;
        var watch = Stopwatch.StartNew();
        bool eventSeen = false, taskbarSeen = false;
        long taskbarSince = -1;
        IntPtr ready = IntPtr.Zero;
        try
        {
            while (watch.ElapsedMilliseconds < ShellReadyMaxMs && !cancel.IsCancellationRequested)
            {
                if (ready == IntPtr.Zero) ready = OpenEvent(Synchronize, false, "msgina: ShellReadyEvent");
                eventSeen = ready != IntPtr.Zero && WaitForSingleObject(ready, 0) == 0;
                taskbarSeen = FindWindow("Shell_TrayWnd", null) != IntPtr.Zero;
                if (taskbarSeen && taskbarSince < 0) taskbarSince = watch.ElapsedMilliseconds;
                // Without a readable event, the taskbar plus a short settle after it appears is the signal; a host that has
                // been up for a while has long had a ready shell, so it skips the settle.
                bool settled = taskbarSeen && (watch.ElapsedMilliseconds - taskbarSince >= 1_500 || Uptime.ElapsedMilliseconds >= 6_000);
                if (taskbarSeen && (eventSeen || (ready == IntPtr.Zero && settled))) break;
                if (cancel.WaitHandle.WaitOne(100)) break;
            }
        }
        finally { if (ready != IntPtr.Zero) CloseHandle(ready); }
        if (cancel.IsCancellationRequested)
        {
            Log.Info($"seat shell readiness wait cancelled after {watch.ElapsedMilliseconds} ms (taskbar={taskbarSeen})");
            return false;
        }
        Volatile.Write(ref _shellReady, 1);
        Log.Info($"seat shell readiness before first launch: event={eventSeen}, taskbar={taskbarSeen}, waited {watch.ElapsedMilliseconds} ms, host up {Uptime.ElapsedMilliseconds} ms");
        return true;
    }
}
