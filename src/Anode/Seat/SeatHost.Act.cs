using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Anode.Core.Agents;
using Anode.Core.Bridge;
using Anode.Core.Capture;
using Anode.Core.Desktop;
using Anode.Core.Input;

namespace Anode.Seat;

/// <summary>
/// seat_act: a verified multi-step plan in one tool call. The host orchestrates; UIA steps run one per worker request;
/// physical input, window waits and pixel waits run here so held keys stay owned by this process. The foreground
/// baseline is fixed: only a wait_window that sees its explicitly matched window in the foreground may move it.
/// Every stop says what the stopped step did (not_started, dispatched, effect_unknown, failed); nothing is replayed.
/// </summary>
internal static partial class SeatHost
{
    private sealed record WindowRow(WindowTarget Target, string Title, string Process, bool Foreground);

    private sealed class ActStop(string reason, string effect, string message, JsonObject? evidence = null) : Exception(message)
    {
        public string Reason { get; } = reason;
        public string Effect { get; } = effect;
        public JsonObject? Evidence { get; } = evidence;
    }

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    private const uint GaRoot = 2;

    private static List<WindowRow> SeatWindows() => SeatWindows(out _);

    private static List<WindowRow> SeatWindows(out bool complete) => WindowAccess.List(out complete).OfType<JsonObject>().Select(w => new WindowRow(
        WindowTarget.FromJson(w.Obj("target")!), w.Str("title") ?? "", w.Str("process") ?? "", w.Bool("foreground") == true)).ToList();

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size; public uint Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int CaretLeft, CaretTop, CaretRight, CaretBottom;
    }
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    /// <summary>The Win32 window that holds keyboard focus in the foreground thread, or zero when unknown.</summary>
    private static IntPtr FocusWindow()
    {
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(0, ref info) ? info.Focus : IntPtr.Zero;
    }

    private enum Presence { Present, Gone, Unknown }

    /// <summary>Whether a known window is still there. Only a closed, reused or hidden window is gone; a window whose
    /// process cannot be read is unknown, never gone.</summary>
    private static Presence PresenceOf(WindowTarget known)
    {
        var handle = new IntPtr(known.Handle);
        WindowTarget now;
        try { now = WindowAccess.Identify(handle); }
        catch (InvalidOperationException) { return Presence.Gone; }
        catch (Exception ex) when (ex is ArgumentException or System.ComponentModel.Win32Exception) { return Presence.Unknown; }
        if (now != known) return Presence.Gone;
        return Core.Native.Native.IsWindowVisible(handle) ? Presence.Present : Presence.Gone;
    }

    private static WindowTarget? ForegroundTarget()
    {
        var fg = WindowAccess.ForegroundRoot();
        if (fg == IntPtr.Zero) return null;
        try { return WindowAccess.Identify(fg); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    private static JsonObject Summary(WindowRow row) => new()
    {
        ["windowId"] = Desktop.PublicWindowId(row.Target), ["title"] = Truncated(row.Title, 120), ["process"] = row.Process
    };

    private static string Truncated(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

    /// <summary>What actually holds the foreground, for diagnostics, even when it is not a listed seat window.</summary>
    private static JsonObject DescribeForeground()
    {
        var fg = Core.Native.Native.GetForegroundWindow();
        if (fg == IntPtr.Zero) return new JsonObject { ["none"] = true };
        var title = new System.Text.StringBuilder(256);
        Core.Native.Native.GetWindowText(fg, title, title.Capacity);
        var cls = new System.Text.StringBuilder(256);
        GetClassName(fg, cls, cls.Capacity);
        GetWindowThreadProcessId(fg, out uint pid);
        var root = GetAncestor(fg, GaRoot);
        var owner = GetWindow(fg, 4);
        return new JsonObject
        {
            ["title"] = Truncated(title.ToString(), 120), ["className"] = cls.ToString(),
            ["process"] = Core.Native.ProcessFacts.Name(pid), ["visible"] = Core.Native.Native.IsWindowVisible(fg),
            ["isRoot"] = root == fg, ["hasOwner"] = owner != IntPtr.Zero
        };
    }

    private static bool RowMatches(WindowRow row, JsonObject selector) =>
        (selector.Str("process") is not { } p || string.Equals(row.Process, p, StringComparison.OrdinalIgnoreCase))
        && (selector.Str("titleContains") is not { } t || row.Title.Contains(t, StringComparison.OrdinalIgnoreCase))
        && (selector.Bool("foreground") != true || row.Foreground);

    /// <summary>Resolves a window selector to exactly one seat window, or throws ActStop explaining why not.</summary>
    private static WindowRow ResolveWindow(JsonObject selector)
    {
        var rows = SeatWindows();
        if (selector.Str("windowId") is { } windowId)
        {
            WindowTarget target;
            try { target = Desktop.ResolveWindowId(windowId); WindowAccess.Verify(target); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                throw new ActStop("target_not_found", "not_started", $"Window {windowId} is no longer available: {ex.Message}");
            }
            return rows.FirstOrDefault(r => r.Target == target) is { } row && RowMatches(row, selector)
                ? row : throw new ActStop("target_not_found", "not_started", $"Window {windowId} does not match the selector.");
        }
        var matches = rows.Where(r => RowMatches(r, selector)).ToList();
        if (matches.Count == 1) return matches[0];
        if (matches.Count == 0) throw new ActStop("target_not_found", "not_started", "No seat window matches the window selector.");
        throw new ActStop("ambiguous_target", "not_started", "More than one seat window matches the window selector; narrow it with process, titleContains or windowId.",
            new JsonObject { ["candidates"] = new JsonArray(matches.Take(3).Select(m => (JsonNode)Summary(m)).ToArray()) });
    }

    private static Rectangle? Region(JsonObject step) => step.Obj("region") is { } r
        ? new Rectangle(r.Int("x")!.Value, r.Int("y")!.Value, r.Int("width")!.Value, r.Int("height")!.Value) : null;

    private static async Task<JsonObject> ExecuteActAsync(JsonObject r, CancellationToken cancel)
    {
        var args = AgentAccess.Arguments(r);
        if (Mcp.Tools.ValidateArguments("seat_act", args) is { } invalid) return JsonLine.Fail(invalid);
        int requestTimeout = r.Int("timeoutMs") ?? 60_000;
        int requestedBudget = args.Int("budgetMs") ?? 20_000;
        // Reserve time for the reply; never inflate a short remaining deadline.
        int budgetMs = Math.Min(requestedBudget, requestTimeout - 3_000);
        if (budgetMs < 1_000)
        {
            var late = JsonLine.Fail($"Only {Math.Max(0, requestTimeout)} ms were left for this request; nothing was executed.");
            late["errorCode"] = "budget_exceeded";
            return late;
        }
        if (budgetMs < requestedBudget)
        {
            var shrunk = (JsonObject)args.DeepClone();
            shrunk["budgetMs"] = budgetMs;
            if (Mcp.Tools.ValidateArguments("seat_act", shrunk) is { } shrunkInvalid)
                return JsonLine.Fail(shrunkInvalid + $" (The request had only {budgetMs} ms of budget left.)");
        }

        var steps = args["steps"]!.AsArray().OfType<JsonObject>().ToArray();
        var watch = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(budgetMs);
        var token = deadline.Token;
        int Remaining() => budgetMs - (int)watch.ElapsedMilliseconds;

        var before = SeatWindows();
        WindowTarget? bound = ForegroundTarget();
        static bool IsWait(string? action) => action is "wait_window" or "wait_control" or "wait_pixels" or "wait_ms";

        // The guard every action step passes first: a bound foreground exists (a plan may start with nothing in front and
        // bind with a foreground wait), it still holds the foreground, and nothing modal blocks it.
        string? GuardProblem()
        {
            if (bound is null) return "no_foreground_window";
            var fg = WindowAccess.ForegroundRoot();
            if (fg == IntPtr.Zero || fg.ToInt64() != bound.Handle) return "window_changed";
            if (WindowAccess.HasOwnedModalDialog(fg)) return "modal_opened";
            return null;
        }
        void Guard()
        {
            if (GuardProblem() is not { } problem) return;
            throw new ActStop(problem, "not_started", problem switch
            {
                "modal_opened" => "A modal dialog blocks the bound window. Add a wait_window step for the dialog if it was expected.",
                "no_foreground_window" => "No seat window was in the foreground to guard this step. Focus the target window first, or add a wait_window step with state foreground.",
                _ => "The foreground window changed unexpectedly. Add a wait_window step for windows the plan opens or switches to."
            });
        }
        void GuardIdentity()
        {
            Guard();
            // Re-check identity too, so a reused HWND cannot pass as the bound window.
            if (bound is not null && ForegroundTarget() != bound)
                throw new ActStop("window_changed", "not_started", "The foreground window is no longer the bound window (its process changed).");
        }
        // The last check before physical input leaves this process: nothing is sent once the budget or request ended.
        void BeforeDispatch()
        {
            if (cancel.IsCancellationRequested) throw new ActStop("cancelled", "not_started", "The plan was cancelled.");
            if (token.IsCancellationRequested || Remaining() <= 0)
                throw new ActStop("budget_exceeded", "not_started", $"The plan reached its {budgetMs} ms budget before the input was sent.");
        }

        async Task<JsonObject> Worker(JsonObject request, int timeoutMs)
        {
            request["actTimeoutMs"] = Math.Max(200, Math.Min(timeoutMs, Remaining()));
            // The worker re-checks the bound foreground (handle and identity) right before it dispatches.
            if (request.Str("op") is "act_uia" or "act_focus_watch" && bound is not null) request["expectForeground"] = bound.ToJson();
            // A request that only reads (a wait, a clickable point, a focus check/watch) cannot have changed anything.
            string failedEffect = request.Str("op") is "act_wait_control" or "act_focus_watch" || request.Str("step") is "point" or "focus_check"
                ? "failed" : "effect_unknown";
            try { return await Desktop.RunWorkerAsync(request, token).ConfigureAwait(false); }
            catch (TimeoutException ex) { throw new ActStop("worker_timeout", failedEffect, ex.Message); }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new ActStop("budget_exceeded", failedEffect, $"The plan reached its {budgetMs} ms budget during a step.");
            }
            // A broken worker pipe ends this step, not the plan's report: the trace so far is kept.
            catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
            {
                throw new ActStop("worker_failed", failedEffect, ex.Message);
            }
        }

        static JsonObject WorkerOutcome(JsonObject result)
        {
            if (result.Bool("ok") == true) return result;
            var evidence = new JsonObject();
            if (result["target"] is JsonObject t) evidence["target"] = t.DeepClone();
            if (result["candidates"] is JsonArray c) evidence["candidates"] = c.DeepClone();
            if (result["readbackLength"] is { } len) evidence["readbackLength"] = len.DeepClone();
            if (result["actual"] is JsonObject actual) evidence["actual"] = actual.DeepClone();
            if (result["unavailableFields"] is JsonArray unavail) evidence["unavailableFields"] = unavail.DeepClone();
            throw new ActStop(result.Str("reason") ?? "step_failed", result.Str("effect") ?? "failed", result.Str("error") ?? "The step failed.", evidence);
        }

        var trace = new JsonArray();
        int completed = 0;
        ActStop? stopped = null;
        int? stoppedAt = null;
        // Baselines for wait_pixels steps, keyed by the wait step's index, taken before the step meant to cause the change.
        var pixelBaselines = new Dictionary<int, ulong>();
        string? lastCondition = null;

        for (int i = 0; i < steps.Length; i++)
        {
            var step = steps[i];
            string action = step.Str("action")!;
            var entry = new JsonObject { ["index"] = i, ["action"] = action };
            var stepWatch = Stopwatch.StartNew();
            try
            {
                if (cancel.IsCancellationRequested) throw new ActStop("cancelled", "not_started", "The plan was cancelled.");
                if (Remaining() <= 0) throw new ActStop("budget_exceeded", "not_started", $"The plan reached its {budgetMs} ms budget before step {i}.");

                // A pixel change is measured against the screen as it was before the step meant to cause it.
                if (i + 1 < steps.Length && steps[i + 1].Str("action") == "wait_pixels" && (steps[i + 1].Str("mode") ?? "change_then_stable") is "change" or "change_then_stable")
                {
                    try { pixelBaselines[i + 1] = ScreenCapture.Fingerprint(Region(steps[i + 1])); }
                    catch (InvalidOperationException ex) { throw new ActStop("capture_unavailable", "not_started", ex.Message); }
                }

                switch (action)
                {
                    case "invoke": case "set_value": case "set_toggle": case "select": case "expand": case "collapse": case "focus":
                    {
                        var window = ResolveWindow(step.Obj("window")!);
                        entry["window"] = Summary(window);
                        GuardIdentity();
                        if (WindowAccess.HasOwnedModalDialog(new IntPtr(window.Target.Handle)))
                            throw new ActStop("modal_opened", "not_started", "A modal dialog blocks the target window.");
                        var request = new JsonObject
                        {
                            ["op"] = "act_uia", ["step"] = action, ["target"] = window.Target.ToJson(),
                            ["control"] = step.Obj("control")!.DeepClone()
                        };
                        if (step.Str("value") is { } value) request["value"] = value;
                        if (step.Bool("on") is bool on) request["state"] = on;
                        if (step.Bool("allowReformat") is bool allow) request["allowReformat"] = allow;
                        var result = WorkerOutcome(await Worker(request, 10_000).ConfigureAwait(false));
                        entry["effect"] = result.Str("effect");
                        entry["target"] = result["target"]?.DeepClone();
                        if (result["reformatted"] is { } reformatted) entry["reformatted"] = reformatted.DeepClone();
                        break;
                    }
                    case "click":
                    {
                        GuardIdentity();
                        int x, y;
                        if (step.Obj("control") is { } control)
                        {
                            var window = ResolveWindow(step.Obj("window")!);
                            entry["window"] = Summary(window);
                            var point = WorkerOutcome(await Worker(new JsonObject
                            {
                                ["op"] = "act_uia", ["step"] = "point", ["target"] = window.Target.ToJson(), ["control"] = control.DeepClone()
                            }, 10_000).ConfigureAwait(false));
                            x = point.Int("x")!.Value; y = point.Int("y")!.Value;
                            entry["target"] = point["target"]?.DeepClone();
                            if (!ScreenCapture.SeatBounds().Contains(x, y))
                                throw new ActStop("target_obscured", "not_started", "The control's clickable point lies outside the seat's screen.");
                            var hit = GetAncestor(WindowFromPoint(new Point(x, y)), GaRoot);
                            if (hit.ToInt64() != window.Target.Handle)
                                throw new ActStop("target_obscured", "not_started", "Another window covers the control's clickable point.");
                            GuardIdentity();
                        }
                        else
                        {
                            x = step.Int("x")!.Value; y = step.Int("y")!.Value;
                            if (!ScreenCapture.SeatBounds().Contains(x, y))
                                throw new ActStop("invalid_coordinates", "not_started", $"({x}, {y}) lies outside the seat's screen.");
                        }
                        BeforeDispatch();
                        string? guardReason = null;
                        long expectedHit = step.Obj("control") is null ? 0 : ResolveWindow(step.Obj("window")!).Target.Handle;
                        // Between presses: same foreground, pointer still on the point, and (for a control) the same window under it.
                        string? ClickGuard()
                        {
                            if (GuardProblem() is { } problem) return problem;
                            if (!GetCursorPos(out var at) || Math.Abs(at.X - x) > 1 || Math.Abs(at.Y - y) > 1) return "pointer_moved";
                            if (expectedHit != 0 && GetAncestor(WindowFromPoint(new Point(x, y)), GaRoot).ToInt64() != expectedHit) return "target_obscured";
                            return null;
                        }
                        try
                        {
                            InputInjector.Click(step.Str("button") ?? "left", x, y, step.Int("count") ?? 1, step.Int("holdMs") ?? 20, token,
                                () => (guardReason = ClickGuard()) is null ? null : "The target changed between clicks.");
                        }
                        catch (Core.Input.TextTyping.Refused) when (guardReason is not null)
                        {
                            throw new ActStop(guardReason, "dispatched", $"A later press of a multi-click was withheld ({guardReason}); earlier presses were sent.");
                        }
                        entry["effect"] = "dispatched";
                        entry["point"] = new JsonObject { ["x"] = x, ["y"] = y };
                        break;
                    }
                    case "type":
                    case "key":
                    {
                        GuardIdentity();
                        long focusWatchId = 0;
                        if (step.Obj("control") is { } control)
                        {
                            var window = ResolveWindow(step.Obj("window")!);
                            entry["window"] = Summary(window);
                            if (action == "type")
                            {
                                // Watch the resolved control's exact RuntimeId with a UIA focus-changed handler and
                                // per-character checks so same-window focus jumps stop the next character.
                                var started = WorkerOutcome(await Worker(new JsonObject
                                {
                                    ["op"] = "act_focus_watch", ["phase"] = "start", ["target"] = window.Target.ToJson(), ["control"] = control.DeepClone()
                                }, 10_000).ConfigureAwait(false));
                                entry["target"] = started["target"]?.DeepClone();
                                if (started.Bool("focused") != true)
                                    throw new ActStop("focus_mismatch", "not_started", "Keyboard focus is not on the expected control. Add a focus step first.");
                                focusWatchId = started["watchId"]?.GetValue<long>() ?? 0;
                                if (focusWatchId <= 0)
                                    throw new ActStop("focus_unverified", "not_started", "Could not establish a focus watch for the target control.");
                            }
                            else
                            {
                                var check = WorkerOutcome(await Worker(new JsonObject
                                {
                                    ["op"] = "act_uia", ["step"] = "focus_check", ["target"] = window.Target.ToJson(), ["control"] = control.DeepClone()
                                }, 10_000).ConfigureAwait(false));
                                entry["target"] = check["target"]?.DeepClone();
                                if (check.Bool("focused") != true)
                                    throw new ActStop("focus_mismatch", "not_started", "Keyboard focus is not on the expected control. Add a focus step first.");
                                GuardIdentity();
                            }
                        }
                        if (action == "type")
                        {
                            JsonObject? typed = null;
                            string? guardReason = null;
                            JsonObject? stopWatch = null;
                            string? stopWatchError = null;
                            try
                            {
                                GuardIdentity();
                                BeforeDispatch();
                                IntPtr focusAtStart = focusWatchId > 0 ? FocusWindow() : IntPtr.Zero;
                                string? TypeGuard()
                                {
                                    if (GuardProblem() is { } problem) return problem;
                                    if (focusAtStart != IntPtr.Zero && FocusWindow() != focusAtStart) return "focus_moved";
                                    if (focusWatchId <= 0) return null;
                                    if (cancel.IsCancellationRequested) return "cancelled";
                                    if (token.IsCancellationRequested || Remaining() <= 0) return "budget_exceeded";
                                    try
                                    {
                                        var checkReq = new JsonObject
                                        {
                                            ["op"] = "act_focus_watch", ["phase"] = "check", ["watchId"] = focusWatchId,
                                            ["actTimeoutMs"] = Math.Clamp(Remaining(), 200, 500)
                                        };
                                        var checkRes = Desktop.RunWorkerAsync(checkReq, token).GetAwaiter().GetResult();
                                        if (checkRes.Bool("ok") != true) return "focus_unverified";
                                        if (checkRes.Bool("focused") != true)
                                            return checkRes.Str("reason") is "watch_lost" or "watch_unverified" ? "focus_unverified" : "focus_moved";
                                    }
                                    catch (OperationCanceledException) { return cancel.IsCancellationRequested ? "cancelled" : "budget_exceeded"; }
                                    catch (Exception) { return "focus_unverified"; }
                                    // Final local guard right before keystroke injection closes the IPC round-trip gap.
                                    if (cancel.IsCancellationRequested) return "cancelled";
                                    if (token.IsCancellationRequested || Remaining() <= 0) return "budget_exceeded";
                                    if (GuardProblem() is { } afterProblem) return afterProblem;
                                    if (focusAtStart != IntPtr.Zero && FocusWindow() != focusAtStart) return "focus_moved";
                                    return null;
                                }
                                static string GuardMessage(string reason) => reason switch
                                {
                                    "cancelled" => "The plan was cancelled while typing.",
                                    "budget_exceeded" => "The plan reached its budget while typing.",
                                    "focus_unverified" => "Keyboard focus could not be verified before the next character.",
                                    "focus_moved" => "Keyboard focus moved away from the expected control while typing.",
                                    "modal_opened" => "A modal dialog opened while typing.",
                                    _ => "The foreground window changed while typing."
                                };
                                typed = InputInjector.TypeText(step.Str("text")!, step.Int("perCharMs"), Math.Max(50, Remaining()), token,
                                    () => (guardReason = TypeGuard()) is null ? null : GuardMessage(guardReason));
                            }
                            finally
                            {
                                if (focusWatchId > 0)
                                {
                                    try
                                    {
                                        stopWatch = await Desktop.RunWorkerAsync(new JsonObject
                                        {
                                            ["op"] = "act_focus_watch", ["phase"] = "stop", ["watchId"] = focusWatchId, ["actTimeoutMs"] = 1500
                                        }, CancellationToken.None).ConfigureAwait(false);
                                    }
                                    catch (Exception ex) { stopWatchError = ex.Message; }
                                }
                            }
                            if (typed!.Bool("ok") != true)
                            {
                                var progress = typed.Obj("result") ?? typed;
                                var evidence = new JsonObject();
                                foreach (string k in new[] { "typed", "total", "nextIndex", "partlySent" })
                                    if (progress[k] is { } v) evidence[k] = v.DeepClone();
                                bool partly = progress.Bool("partlySent") == true || (progress.Int("typed") ?? 0) > 0;
                                throw new ActStop(guardReason ?? (token.IsCancellationRequested ? "budget_exceeded" : "typing_failed"),
                                    partly ? "dispatched" : "not_started", typed.Str("error") ?? "Typing did not complete.", evidence);
                            }
                            entry["effect"] = "dispatched";
                            entry["characters"] = typed.Obj("result")?.Int("typed") ?? step.Str("text")!.Length;
                            // Final check against the locked RuntimeId + drained drift flag catches a jump right after the last key.
                            if (focusWatchId > 0)
                            {
                                if (stopWatchError is not null || stopWatch is null || stopWatch.Bool("ok") != true)
                                    throw new ActStop("focus_unverified", "dispatched", $"The text was sent, but focus could not be re-checked: {stopWatchError ?? stopWatch?.Str("error") ?? "worker failed"}");
                                if (stopWatch.Bool("focused") != true)
                                {
                                    string why = stopWatch.Str("reason") ?? "focus_moved";
                                    if (why is "watch_lost" or "watch_unverified")
                                        throw new ActStop("focus_unverified", "dispatched", "The text was sent, but the focus watch could not verify the final focus state.");
                                    throw new ActStop("focus_moved", "dispatched", why == "focus_drifted"
                                        ? "The text was sent, but keyboard focus drifted away from the expected control during typing; some characters may have gone elsewhere."
                                        : "The text was sent, but keyboard focus is no longer on the expected control; some characters may have gone elsewhere.");
                                }
                            }
                        }
                        else
                        {
                            BeforeDispatch();
                            InputInjector.Press(step.Str("keys")!, step.Int("holdMs") ?? 40, useScanCode: true, token);
                            entry["effect"] = "dispatched";
                        }
                        break;
                    }
                    case "scroll":
                        GuardIdentity();
                        BeforeDispatch();
                        InputInjector.Scroll(step.Int("amount") ?? -3, step.Bool("horizontal") ?? false);
                        entry["effect"] = "dispatched";
                        break;

                    case "wait_window":
                    {
                        var selector = step.Obj("window")!;
                        string state = step.Str("state") ?? "appear";
                        int limit = Math.Min(step.Int("timeoutMs") ?? 10_000, Remaining());
                        // A windowId is resolved once: an unknown or stale reference is a bad plan, not a closed window.
                        WindowTarget? known = null;
                        if (selector.Str("windowId") is { } id)
                        {
                            try { known = Desktop.ResolveWindowId(id); }
                            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                            {
                                throw new ActStop("invalid_window_reference", "not_started", $"Window {id} is not a known window reference: {ex.Message}");
                            }
                            if (state != "disappear")
                            {
                                try { WindowAccess.Verify(known); }
                                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                                {
                                    throw new ActStop("invalid_window_reference", "not_started", $"Window {id} no longer exists: {ex.Message}");
                                }
                            }
                        }
                        var waitWatch = Stopwatch.StartNew();
                        WindowRow? matched = null;
                        int lastCount = 0, emptyPolls = 0;
                        bool unknownSeen = false;
                        while (true)
                        {
                            var all = SeatWindows(out bool complete);
                            var rows = all.Where(w => RowMatches(w, selector)).ToList();
                            if (known is not null) rows = rows.Where(w => w.Target == known).ToList();
                            lastCount = rows.Count;
                            bool done;
                            if (state == "disappear")
                            {
                                if (known is not null)
                                {
                                    var presence = rows.Count == 0 ? PresenceOf(known) : Presence.Present;
                                    unknownSeen |= presence == Presence.Unknown;
                                    done = presence == Presence.Gone;
                                }
                                else
                                {
                                    // Absence by selector needs two empty looks in a row, each over a complete window list.
                                    emptyPolls = rows.Count == 0 && complete ? emptyPolls + 1 : 0;
                                    unknownSeen |= rows.Count == 0 && !complete;
                                    done = emptyPolls >= 2;
                                }
                            }
                            else done = state == "foreground" ? rows.Count == 1 && rows[0].Foreground : rows.Count == 1;
                            // Judge against completion time, so a slow poll that finishes after the limit never succeeds late.
                            long finishedAt = waitWatch.ElapsedMilliseconds;
                            if (done && finishedAt <= limit) { matched = rows.FirstOrDefault(); break; }
                            if (finishedAt >= limit)
                            {
                                bool budgetCapped = limit < (step.Int("timeoutMs") ?? 10_000);
                                string reason = budgetCapped ? "budget_exceeded"
                                    : state == "disappear" && unknownSeen ? "target_unproven"
                                    : lastCount > 1 ? "ambiguous_target" : "condition_timeout";
                                throw new ActStop(reason, "failed",
                                    $"wait_window '{state}' was not satisfied within {limit} ms ({lastCount} matching window(s){(unknownSeen ? "; some windows could not be read, so absence was not proven" : "")}).",
                                    new JsonObject { ["actualForeground"] = DescribeForeground() });
                            }
                            int pause = (int)Math.Clamp(limit - waitWatch.ElapsedMilliseconds, 1, 100);
                            if (InputInjector.Hold(pause, token))
                                throw new ActStop(cancel.IsCancellationRequested ? "cancelled" : "budget_exceeded", "failed", "The plan ran out of budget while waiting for a window.");
                        }
                        if (Remaining() <= 0) throw new ActStop("budget_exceeded", "failed", "The window condition was met only after the plan's budget ran out.");
                        entry["effect"] = "verified";
                        entry["waitedMs"] = waitWatch.ElapsedMilliseconds;
                        if (matched is not null)
                        {
                            entry["window"] = Summary(matched);
                            // Only an explicit foreground wait moves the guard to another window.
                            if ((step.Bool("bind") ?? true) && state == "foreground" && matched.Foreground)
                            {
                                bound = matched.Target;
                                entry["bound"] = true;
                            }
                        }
                        lastCondition = $"wait_window {state}";
                        break;
                    }
                    case "wait_control":
                    {
                        var window = ResolveWindow(step.Obj("window")!);
                        entry["window"] = Summary(window);
                        int requested = step.Int("timeoutMs") ?? 10_000;
                        int limit = Math.Min(requested, Remaining() - 300);
                        if (limit <= 0) throw new ActStop("budget_exceeded", "not_started", "No budget was left for wait_control.");
                        var waitReq = new JsonObject
                        {
                            ["op"] = "act_wait_control", ["target"] = window.Target.ToJson(), ["control"] = step.Obj("control")!.DeepClone(),
                            ["state"] = step.Str("state") ?? "exists", ["waitMs"] = limit
                        };
                        if (step.Obj("expect") is { } expect) waitReq["expect"] = expect.DeepClone();
                        if (step["read"] is JsonArray read) waitReq["read"] = read.DeepClone();
                        var result = await Worker(waitReq, limit + 3_000).ConfigureAwait(false);
                        if (result.Bool("ok") != true && limit < requested
                            && result.Str("reason") is "condition_timeout" or "assertion_failed" or "readback_unavailable" or "ambiguous_target" or "target_unproven")
                            result["reason"] = "budget_exceeded";
                        result = WorkerOutcome(result);
                        if (Remaining() <= 0) throw new ActStop("budget_exceeded", "failed", "The control condition was met only after the plan's budget ran out.");
                        entry["effect"] = "verified";
                        entry["waitedMs"] = result["waitedMs"]?.DeepClone();
                        if (result["target"] is JsonObject t) entry["target"] = t.DeepClone();
                        if (result["actual"] is JsonObject a) entry["actual"] = a.DeepClone();
                        lastCondition = $"wait_control {step.Str("state") ?? "exists"}";
                        break;
                    }
                    case "wait_pixels":
                    {
                        string mode = step.Str("mode") ?? "change_then_stable";
                        var region = Region(step);
                        int quietMs = step.Int("quietMs") ?? 200;
                        int requested = step.Int("timeoutMs") ?? 5_000;
                        int limit = Math.Min(requested, Remaining());
                        var waitWatch = Stopwatch.StartNew();
                        ulong Capture()
                        {
                            try { return ScreenCapture.Fingerprint(region); }
                            catch (InvalidOperationException ex) { throw new ActStop("capture_unavailable", "failed", ex.Message); }
                        }
                        ulong baseline = mode == "stable" ? Capture() : pixelBaselines.TryGetValue(i, out var before0) ? before0 : Capture();
                        bool changed = mode == "stable";
                        ulong last = baseline;
                        long quietSince = waitWatch.ElapsedMilliseconds;
                        while (true)
                        {
                            ulong now = Capture();
                            long seenAt = waitWatch.ElapsedMilliseconds;
                            bool satisfied = false;
                            if (!changed && now != baseline) { changed = true; last = now; quietSince = seenAt; satisfied = mode == "change"; }
                            else if (changed)
                            {
                                if (now != last) { last = now; quietSince = seenAt; }
                                else satisfied = seenAt - quietSince >= quietMs;
                            }
                            // A frame captured after the step's limit does not count.
                            if (satisfied && seenAt <= limit) break;
                            if (seenAt >= limit)
                                throw new ActStop(limit < requested ? "budget_exceeded" : "condition_timeout", "failed",
                                    $"wait_pixels '{mode}' was not satisfied within {limit} ms (changed: {changed}).");
                            int pause = (int)Math.Clamp(limit - waitWatch.ElapsedMilliseconds, 1, 60);
                            if (InputInjector.Hold(pause, token))
                                throw new ActStop(cancel.IsCancellationRequested ? "cancelled" : "budget_exceeded", "failed", "The plan ran out of budget while waiting for pixels.");
                        }
                        if (Remaining() <= 0) throw new ActStop("budget_exceeded", "failed", "The pixel condition was met only after the plan's budget ran out.");
                        entry["effect"] = "verified";
                        entry["waitedMs"] = waitWatch.ElapsedMilliseconds;
                        lastCondition = $"wait_pixels {mode}";
                        break;
                    }
                    case "wait_ms":
                    {
                        int ms = step.Int("ms")!.Value;
                        if (ms > Remaining()) throw new ActStop("budget_exceeded", "not_started", $"wait_ms {ms} exceeds the remaining budget.");
                        if (InputInjector.Hold(ms, token)) throw new ActStop(cancel.IsCancellationRequested ? "cancelled" : "budget_exceeded", "failed", "wait_ms was interrupted.");
                        entry["effect"] = "verified";
                        break;
                    }
                }
                entry["ok"] = true;
                entry["elapsedMs"] = stepWatch.ElapsedMilliseconds;
                trace.Add(entry);
                completed++;
            }
            catch (ActStop stop)
            {
                stopped = stop;
            }
            catch (OperationCanceledException)
            {
                stopped = new ActStop(cancel.IsCancellationRequested ? "cancelled" : "budget_exceeded", IsWait(action) ? "failed" : "effect_unknown",
                    cancel.IsCancellationRequested ? "The plan was cancelled during a step." : $"The plan reached its {budgetMs} ms budget during a step.");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                stopped = new ActStop("step_failed", IsWait(action) ? "failed" : "effect_unknown", ex.Message);
            }
            if (stopped is not null)
            {
                entry["ok"] = false;
                entry["reason"] = stopped.Reason;
                entry["effect"] = stopped.Effect;
                entry["error"] = stopped.Message;
                if (stopped.Evidence is { } evidence) foreach (var (k, v) in evidence) entry[k] = v?.DeepClone();
                entry["elapsedMs"] = stepWatch.ElapsedMilliseconds;
                trace.Add(entry);
                stoppedAt = i;
                break;
            }
        }

        // Evidence the model needs instead of another observe: what windows changed and which one is in front. Evidence
        // is best effort: a failure here is reported beside the result and never replaces it.
        var payload = new JsonObject
        {
            ["ok"] = stopped is null, ["completed"] = completed, ["total"] = steps.Length, ["steps"] = trace
        };
        WindowRow? foreground = null;
        int added = 0, removed = 0;
        try
        {
            var after = SeatWindows();
            var beforeKeys = before.Select(w => w.Target).ToHashSet();
            var afterKeys = after.Select(w => w.Target).ToHashSet();
            foreground = after.FirstOrDefault(w => w.Foreground);
            var diff = new JsonObject
            {
                ["added"] = new JsonArray(after.Where(w => !beforeKeys.Contains(w.Target)).Take(10).Select(w => (JsonNode)Summary(w)).ToArray()),
                ["removed"] = new JsonArray(before.Where(w => !afterKeys.Contains(w.Target)).Take(10)
                    .Select(w => (JsonNode)new JsonObject { ["title"] = Truncated(w.Title, 120), ["process"] = w.Process }).ToArray()),
                ["retitled"] = new JsonArray(after.Where(w => before.FirstOrDefault(b => b.Target == w.Target) is { } b && b.Title != w.Title).Take(10)
                    .Select(w => (JsonNode)Summary(w)).ToArray())
            };
            added = diff["added"]!.AsArray().Count;
            removed = diff["removed"]!.AsArray().Count;
            payload["foreground"] = foreground is null ? null : Summary(foreground);
            payload["windowsDiff"] = diff;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { payload["windowsDiffError"] = ex.Message; }
        if (lastCondition is not null) payload["lastCondition"] = lastCondition;
        if (stopped is not null)
        {
            string stoppedAction = steps[stoppedAt!.Value].Str("action")!;
            payload["stoppedAt"] = stoppedAt;
            payload["reason"] = stopped.Reason;
            payload["effect"] = stopped.Effect;
            // retrySafe: the whole plan can be sent again as is. stoppedStepRetrySafe: resuming from the stopped step
            // repeats no input. remaining counts the stopped step and every step after it.
            payload["retrySafe"] = completed == 0 && stopped.Effect == "not_started";
            payload["stoppedStepRetrySafe"] = stopped.Effect == "not_started" || IsWait(stoppedAction);
            payload["remaining"] = steps.Length - completed;
        }

        // Optional fresh snapshot for the next step, registered like any observation so its IDs work with seat_element.
        if (stopped is null && args.Obj("observeAfter") is { } observeAfter)
        {
            if (Remaining() < 1_500) payload["observation"] = new JsonObject { ["unavailable"] = "Not enough of the plan's budget was left to observe." };
            else
            {
                try
                {
                    var window = ResolveWindow(observeAfter.Obj("window")!);
                    var observed = await Desktop.HandleAsync("desktop.observe", new JsonObject
                    {
                        ["windowId"] = Desktop.PublicWindowId(window.Target), ["includeScreenshot"] = false,
                        ["maxElements"] = observeAfter.Int("maxElements") ?? 80
                    }, token).ConfigureAwait(false);
                    payload["observation"] = observed.Bool("ok") == true ? observed.Obj("result")!.DeepClone()
                        : new JsonObject { ["unavailable"] = observed.Str("error") };
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    payload["observation"] = new JsonObject
                    {
                        ["unavailable"] = ex is OperationCanceledException ? "The plan's budget ran out while observing." : ex.Message
                    };
                }
            }
        }

        string captureLine = "";
        bool wantShot = stopped is null ? args.Bool("screenshotAfter") == true : args.Bool("screenshotOnFailure") ?? true;
        if (wantShot)
        {
            try
            {
                var shot = ScreenCapture.Capture(960, "jpeg", 80);
                payload["screenshot"] = new JsonObject
                {
                    ["data"] = Convert.ToBase64String(shot.Bytes), ["mimeType"] = shot.MimeType, ["width"] = shot.Width,
                    ["height"] = shot.Height, ["sourceWidth"] = shot.SourceWidth, ["sourceHeight"] = shot.SourceHeight
                };
                captureLine = $" Screenshot {shot.Width}x{shot.Height} (captured at {shot.SourceWidth}x{shot.SourceHeight}).";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { payload["screenshotError"] = ex.Message; }
        }

        long elapsed = watch.ElapsedMilliseconds;
        payload["elapsedMs"] = elapsed;
        string fgLine = foreground is null ? "no foreground window" : $"foreground {foreground.Process} \"{Truncated(foreground.Title, 60)}\"";
        string diffLine = $"{added} new, {removed} closed window(s)";
        string summary = stopped is null
            ? $"seat_act completed {completed}/{steps.Length} step(s) in {elapsed} ms; {fgLine}; {diffLine}.{captureLine}"
            : $"seat_act stopped at step {stoppedAt} ({steps[stoppedAt!.Value].Str("action")}, {stopped.Reason}, effect {stopped.Effect}): {stopped.Message} "
              + $"Completed {completed}/{steps.Length} in {elapsed} ms; {fgLine}; {diffLine}. Do not replay steps whose effect is dispatched or effect_unknown; inspect first.{captureLine}";
        payload["summary"] = summary;
        if (stopped is null) return JsonLine.Ok(payload);
        var failed = JsonLine.Fail(summary);
        failed["errorCode"] = stopped.Reason;
        failed["result"] = payload;
        return failed;
    }
}
