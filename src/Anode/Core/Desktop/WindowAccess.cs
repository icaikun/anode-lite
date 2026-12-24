using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Anode.Core.Session;
using Anode.Core.Native;
using Win = Anode.Core.Native.Native;

namespace Anode.Core.Desktop;

internal sealed record WindowTarget(long Handle, int Pid, long Started)
{
    public JsonObject ToJson() => new() { ["handle"] = Handle, ["pid"] = Pid, ["started"] = Started };
    public static WindowTarget FromJson(JsonObject value) => new(
        value["handle"]!.GetValue<long>(), value["pid"]!.GetValue<int>(), value["started"]!.GetValue<long>());
}

/// <summary>Every HWND is checked against this process's verified seat before use.</summary>
internal static class WindowAccess
{
    internal sealed record ZOrderEntry(bool Visible, bool Minimized, bool Cloaked, bool OwnedByTarget,
        bool Topmost, bool ClickThrough, Rectangle Frame);

    private const uint GwHwndPrev = 3, GwOwner = 4;
    private const int WsExTopmost = 0x8, WsExLayered = 0x80000, WsExTransparent = 0x20;
    private const int DwmwaExtendedFrameBounds = 9, DwmwaCloaked = 14;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool EnumWindows(Win.EnumWindowsProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint source, uint target, bool attach);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr window);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out System.Windows.Interop.MSG message, IntPtr window, uint min, uint max, uint remove);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int length);

    public static WindowTarget Identify(IntPtr handle) => Identify(handle, null);

    /// <summary>Identifies a window; <paramref name="cache"/> shares process facts within one call only.</summary>
    internal static WindowTarget Identify(IntPtr handle, Dictionary<uint, ProcessFacts.Info>? cache)
    {
        if (!IsWindow(handle)) throw new InvalidOperationException("That window has closed. List seat windows again.");
        GetWindowThreadProcessId(handle, out uint pid);
        var info = ProcessFacts.Get(pid, cache);
        if (ProcessFacts.Session(info) != (int)ChildSession.CurrentSessionId())
            throw new InvalidOperationException("Refusing a window outside the seat session.");
        return new WindowTarget(handle.ToInt64(), checked((int)pid), ProcessFacts.StartTicksUtc(info));
    }

    public static IntPtr Verify(WindowTarget target)
    {
        var handle = new IntPtr(target.Handle);
        if (Identify(handle) != target)
            throw new InvalidOperationException("That window reference is stale. List seat windows again.");
        return handle;
    }

    public static JsonArray List() => List(out _);

    /// <param name="complete">False when a visible window could not be identified or the list was cut at 256, so
    /// absence from it proves nothing.</param>
    public static JsonArray List(out bool complete)
    {
        var windows = new JsonArray();
        var cache = new Dictionary<uint, ProcessFacts.Info>();
        bool unreadable = false;
        EnumWindows((handle, _) =>
        {
            if (!Win.IsWindowVisible(handle)) return true;
            try
            {
                var target = Identify(handle, cache);
                var window = DescribeVerified(handle, target, cache);
                window["target"] = target.ToJson();
                windows.Add(window);
            }
            // Closed meanwhile or outside the seat: not one of the seat's windows. Anything else hides a window.
            catch (InvalidOperationException) { }
            catch (Exception ex) when (ex is ArgumentException or System.ComponentModel.Win32Exception) { unreadable = true; }
            return windows.Count < 256;
        }, IntPtr.Zero);
        complete = !unreadable && windows.Count < 256;
        return windows;
    }

    public static Rectangle Bounds(WindowTarget target) => BoundsOf(Verify(target));

    private static Rectangle BoundsOf(IntPtr handle)
    {
        if (!GetWindowRect(handle, out var rect)) throw Win.LastError("Cannot read seat window bounds");
        return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    public static JsonObject Describe(WindowTarget target) => DescribeVerified(Verify(target), target, null);

    /// <summary>Describes a window whose identity the caller verified in this same call.</summary>
    private static JsonObject DescribeVerified(IntPtr handle, WindowTarget target, Dictionary<uint, ProcessFacts.Info>? cache)
    {
        var title = new StringBuilder(1024);
        Win.GetWindowText(handle, title, title.Capacity);
        var className = new StringBuilder(256);
        GetClassName(handle, className, className.Capacity);
        string name = ProcessFacts.Name(ProcessFacts.Get((uint)target.Pid, cache))
            ?? throw new InvalidOperationException("That window's process has exited. List seat windows again.");
        return new JsonObject
        {
            ["pid"] = target.Pid, ["process"] = name, ["title"] = title.ToString(),
            ["className"] = className.ToString(), ["bounds"] = RectangleJson(BoundsOf(handle)),
            ["foreground"] = ForegroundRoot() == handle, ["enabled"] = IsWindowEnabled(handle),
            ["minimized"] = IsIconic(handle), ["maximized"] = IsZoomed(handle)
        };
    }

    /// <summary>
    /// The top-level window that holds the foreground. GetForegroundWindow can return a child control after an
    /// accessibility SetFocus on a Win32 child (seen with a dialog's OK button), so every comparison uses the root.
    /// </summary>
    public static IntPtr ForegroundRoot()
    {
        var foreground = Win.GetForegroundWindow();
        if (foreground == IntPtr.Zero) return IntPtr.Zero;
        var root = Win.GetAncestor(foreground, 2); // GA_ROOT
        return root == IntPtr.Zero ? foreground : root;
    }

    public static JsonObject RectangleJson(Rectangle value) => new()
        { ["x"] = value.X, ["y"] = value.Y, ["width"] = value.Width, ["height"] = value.Height };

    /// <summary>
    /// Detects whether an owner window is currently blocked by a modal dialog.
    /// On Windows, true modal dialogs disable the owner window (!IsWindowEnabled),
    /// whereas modeless floating palettes/inspectors keep the owner enabled.
    /// </summary>
    public static bool HasOwnedModalDialog(IntPtr ownerHandle)
    {
        if (!IsWindow(ownerHandle)) return true;
        return !IsWindowEnabled(ownerHandle);
    }

    /// <summary>Deterministic layout fingerprint for GUI Frame / Layout Guard checks.</summary>
    public static string LayoutFingerprint(Size screenSize)
    {
        var entries = new List<(long Handle, int Pid, Rectangle Bounds, bool Foreground, bool Maximized)>();
        IntPtr foreground = ForegroundRoot();
        uint currentSession = ChildSession.CurrentSessionId();
        var pidSessions = new Dictionary<uint, int>();
        EnumWindows((handle, _) =>
        {
            if (!Win.IsWindowVisible(handle) || IsIconic(handle)) return true;
            GetWindowThreadProcessId(handle, out uint pid);
            if (!pidSessions.TryGetValue(pid, out int session))
            {
                session = ProcessFacts.SessionId(pid) ?? -1;
                pidSessions[pid] = session;
            }
            if (session != (int)currentSession) return true;
            if (GetWindowRect(handle, out var rect))
            {
                var bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
                if (bounds.Width > 0 && bounds.Height > 0)
                    entries.Add((handle.ToInt64(), checked((int)pid), bounds, handle == foreground, IsZoomed(handle)));
            }
            return entries.Count < 128;
        }, IntPtr.Zero);
        return ComputeLayoutFingerprint(screenSize, entries);
    }

    internal static string ComputeLayoutFingerprint(
        Size screenSize,
        IEnumerable<(long Handle, int Pid, Rectangle Bounds, bool Foreground, bool Maximized)> windows)
    {
        var sb = new StringBuilder(512);
        sb.Append(screenSize.Width).Append('x').Append(screenSize.Height).Append('\n');
        foreach (var w in windows)
        {
            sb.Append(w.Handle).Append('|').Append(w.Pid).Append('|')
              .Append(w.Bounds.X).Append(',').Append(w.Bounds.Y).Append(',')
              .Append(w.Bounds.Width).Append(',').Append(w.Bounds.Height).Append('|')
              .Append(w.Foreground ? '1' : '0').Append(w.Maximized ? '1' : '0').Append('\n');
        }
        byte[] hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return "f_" + Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    public static string? InputBlockReason()
    {
        IntPtr foreground = Win.GetForegroundWindow();
        if (foreground == IntPtr.Zero) return null;
        var name = new StringBuilder(256);
        GetClassName(foreground, name, name.Capacity);
        if (name.ToString() != "GameInputServiceWindow") return null;
        GetWindowThreadProcessId(foreground, out uint pid);
        return $"The foreground GameInput service helper (PID {pid}) is blocking normal focus/input in this seat. "
            + "Use accessible control actions or browser automation. An administrator can use scripts/repair-seat-input.ps1 to stop only this seat helper; do not stop the main desktop's services.";
    }

    public static JsonObject Act(WindowTarget target, string action, JsonObject request)
    {
        var handle = Verify(target);
        switch (action)
        {
            case "focus":
                if (IsIconic(handle)) ShowWindowAsync(handle, 9);
                FocusVerifiedWindow(handle);
                if (ForegroundRoot() != handle)
                    throw new InvalidOperationException(InputBlockReason() ?? "Windows refused focus in the seat. Inspect the current window or modal dialog.");
                break;
            case "raise":
                return RaiseVerifiedWindow(handle);
            case "restore": ShowWindowAsync(handle, 9); break;
            case "maximize": ShowWindowAsync(handle, 3); break;
            case "minimize": ShowWindowAsync(handle, 6); break;
            case "close":
                if (!PostMessage(handle, 0x0010, IntPtr.Zero, IntPtr.Zero)) throw Win.LastError("Cannot request window close");
                break;
            case "move":
                if (!SetWindowPos(handle, IntPtr.Zero, request["x"]!.GetValue<int>(), request["y"]!.GetValue<int>(),
                        request["width"]!.GetValue<int>(), request["height"]!.GetValue<int>(), 0x0014))
                    throw Win.LastError("Cannot move seat window");
                break;
            default: throw new ArgumentException("Unknown window action.");
        }
        return new JsonObject { ["requested"] = action, ["note"] = "Inspect again to confirm the resulting window state." };
    }

    private static JsonObject RaiseVerifiedWindow(IntPtr handle)
    {
        if (IsIconic(handle))
        {
            ShowWindowAsync(handle, 4); // SW_SHOWNOACTIVATE
            var watch = Stopwatch.StartNew();
            while (IsIconic(handle) && watch.ElapsedMilliseconds < 500) Thread.Sleep(20);
        }
        Raise();
        if (CoveringWindows(handle).Cover != IntPtr.Zero) WithForegroundInput(handle, Raise);
        var (covering, onTop) = CoveringWindows(handle);
        var result = new JsonObject { ["requested"] = "raise", ["raised"] = false };
        if (IsIconic(handle))
            result["note"] = "The window is still minimized. Use action \"restore\" or \"focus\", then inspect again.";
        else if (covering == IntPtr.Zero && onTop != IntPtr.Zero)
        {
            // Always-on-top windows stay above every normal window, whatever raise or focus do.
            result["raised"] = true;
            var description = DescribeCoveringWindow(onTop);
            result["topmostAbove"] = description;
            result["note"] = $"Raised above every normal window, but the always-on-top window {Label(description)} still overlaps it; "
                + "neither raise nor focus moves a normal window above it. Inspect again to confirm the resulting window state.";
        }
        else if (covering == IntPtr.Zero)
        {
            result["raised"] = true;
            result["note"] = "Raised; no other window overlaps it from above, apart from its own dialogs and click-through overlays. "
                + "Inspect again to confirm the resulting window state.";
        }
        else
        {
            var description = DescribeCoveringWindow(covering);
            result["coveredBy"] = description;
            result["note"] = $"Windows kept this window behind {Label(description)}, which overlaps it from above. "
                + (description["foreground"]!.GetValue<bool>()
                    ? "A raise can be blocked by Windows' foreground rules. " : "")
                + "Use action \"focus\" to bring it forward and give it keyboard focus.";
        }
        return result;

        void Raise()
        {
            // HWND_TOP; SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE on both attempts.
            if (!SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, 0x0013)) throw Win.LastError("Cannot raise seat window");
        }
    }

    // App titles can contain terminal controls; the note is also the CLI summary.
    private static string Label(JsonObject window) =>
        $"\"{string.Concat(window["title"]!.GetValue<string>().Select(c => char.IsControl(c) ? ' ' : c))}\" ({window["process"]!.GetValue<string>()})";

    /// <summary>The nearest always-on-top window over a normal target, which no raise can pass; null for a topmost target.</summary>
    internal static int? FirstTopmostCovering(Rectangle target, bool targetTopmost, IReadOnlyList<ZOrderEntry> above) =>
        targetTopmost ? null : FirstCovering(target, true, above.Select(entry => entry.Topmost ? entry : entry with { Visible = false }).ToList());

    internal static int? FirstCovering(Rectangle target, bool targetTopmost, IReadOnlyList<ZOrderEntry> above)
    {
        if (target.Width <= 0 || target.Height <= 0) return null;
        for (int i = 0; i < above.Count; i++)
        {
            var candidate = above[i];
            if (!candidate.Visible || candidate.Minimized || candidate.Cloaked || candidate.OwnedByTarget
                || (!targetTopmost && candidate.Topmost) || candidate.ClickThrough) continue;
            var overlap = Rectangle.Intersect(target, candidate.Frame);
            if (overlap.Width > 0 && overlap.Height > 0) return i;
        }
        return null;
    }

    private static (IntPtr Cover, IntPtr OnTop) CoveringWindows(IntPtr handle)
    {
        var frame = VisibleFrame(handle);
        bool topmost = (Win.GetWindowLong(handle, Win.GWL_EXSTYLE) & WsExTopmost) != 0;
        var handles = new List<IntPtr>();
        var above = new List<ZOrderEntry>();
        for (var candidate = GetWindow(handle, GwHwndPrev); candidate != IntPtr.Zero && above.Count < 512;
             candidate = GetWindow(candidate, GwHwndPrev))
        {
            int style = Win.GetWindowLong(candidate, Win.GWL_EXSTYLE);
            bool cloaked = Win.DwmGetWindowAttribute(candidate, DwmwaCloaked, out int cloak, sizeof(int)) == 0 && cloak != 0;
            bool owned = false;
            var owner = GetWindow(candidate, GwOwner);
            for (int i = 0; owner != IntPtr.Zero && i < 32; i++, owner = GetWindow(owner, GwOwner))
                if (owner == handle) { owned = true; break; }
            handles.Add(candidate);
            above.Add(new ZOrderEntry(Win.IsWindowVisible(candidate), IsIconic(candidate), cloaked, owned,
                (style & WsExTopmost) != 0, (style & (WsExLayered | WsExTransparent)) == (WsExLayered | WsExTransparent),
                VisibleFrame(candidate)));
        }
        return (FirstCovering(frame, topmost, above) is int index ? handles[index] : IntPtr.Zero,
            FirstTopmostCovering(frame, topmost, above) is int onTop ? handles[onTop] : IntPtr.Zero);
    }

    private static Rectangle VisibleFrame(IntPtr handle)
    {
        if (Win.DwmGetWindowAttribute(handle, DwmwaExtendedFrameBounds, out Win.Rect frame, Marshal.SizeOf<Win.Rect>()) == 0)
            return Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom);
        return GetWindowRect(handle, out var rect)
            ? Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom) : Rectangle.Empty;
    }

    private static JsonObject DescribeCoveringWindow(IntPtr handle)
    {
        var title = new StringBuilder(201); // GetWindowText reserves one character for the terminator.
        Win.GetWindowText(handle, title, title.Capacity);
        var className = new StringBuilder(256);
        GetClassName(handle, className, className.Capacity);
        var result = new JsonObject
        {
            ["title"] = title.ToString(), ["process"] = "unknown", ["className"] = className.ToString(),
            ["foreground"] = ForegroundRoot() == handle
        };
        try
        {
            GetWindowThreadProcessId(handle, out uint pid);
            if (ProcessFacts.Name(pid) is { } coveringName) result["process"] = coveringName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        // The covering window can close during observation or fail the seat-session check.
        try { result["target"] = Identify(handle).ToJson(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return result;
    }

    private static void FocusVerifiedWindow(IntPtr handle)
    {
        if (ForegroundRoot() == handle) return;
        bool requested = Win.SetForegroundWindow(handle);
        if (WaitForForeground(handle, requested ? 500 : 0)) return;
        WithForegroundInput(handle, () =>
        {
            BringWindowToTop(handle);
            Win.SetForegroundWindow(handle);
            WaitForForeground(handle, 500);
        });
    }

    private static void WithForegroundInput(IntPtr handle, Action action)
    {
        // A fresh worker does not own the foreground input queue. Temporarily join
        // the verified seat foreground thread; never attach across sessions. This
        // runs in the disposable worker so a hung app cannot stall the host.
        var foreground = Win.GetForegroundWindow();
        if (foreground == IntPtr.Zero) return;
        uint thread = GetWindowThreadProcessId(foreground, out uint owner);
        // System-owned foreground helpers may deny reading process start times.
        // Session lookup needs no process handle; the action target still uses its
        // full HWND/PID/start-time reference above.
        if (ProcessFacts.SessionId(owner) != (int)ChildSession.CurrentSessionId())
            throw new InvalidOperationException("Refusing foreground input access outside the verified seat.");
        uint current = GetCurrentThreadId();
        uint targetThread = GetWindowThreadProcessId(handle, out _);
        PeekMessage(out _, IntPtr.Zero, 0, 0, 0); // Ensure this short-lived MTA worker owns a message queue.
        bool attached = thread != current && AttachThreadInput(current, thread, true);
        bool targetAttached = targetThread != current && targetThread != thread && AttachThreadInput(current, targetThread, true);
        try
        {
            action();
        }
        finally
        {
            if (targetAttached) AttachThreadInput(current, targetThread, false);
            if (attached) AttachThreadInput(current, thread, false);
        }
    }

    private static bool WaitForForeground(IntPtr handle, int milliseconds)
    {
        var watch = Stopwatch.StartNew();
        do
        {
            if (ForegroundRoot() == handle) return true;
            if (watch.ElapsedMilliseconds >= milliseconds) break;
            Thread.Sleep(20);
        } while (true);
        return false;
    }
}
