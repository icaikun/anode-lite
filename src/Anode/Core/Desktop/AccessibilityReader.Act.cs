using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using Anode.Core.Bridge;

namespace Anode.Core.Desktop;

/// <summary>
/// Single UIA steps for seat_act, run in the verified desktop worker. Targets are resolved by selector at execution
/// time and must be proven unique. Every result carries a public effect: verified, dispatched, effect_unknown, failed
/// or not_started, so the host can stop a batch without guessing from prose. Nothing here sends an action twice.
/// </summary>
internal static partial class AccessibilityReader
{
    internal sealed record Selector(string? AutomationId, string? Name, string? NameContains, string? Role, string? TextContains, bool IncludeOffscreen)
    {
        public static Selector From(JsonObject o) => new(o.Str("automationId"), o.Str("name"), o.Str("nameContains"),
            o.Str("role"), o.Str("textContains"), o.Bool("includeOffscreen") ?? false);
        public bool Empty => AutomationId is null && Name is null && NameContains is null && Role is null && TextContains is null;
    }

    private sealed record Match(AutomationElement Element, int[] RuntimeId, int[] Path);

    /// <summary>Complete is true only when every reachable control was examined without a provider error or early stop.</summary>
    private sealed record Resolution(List<Match> Matches, bool Complete, int Visited);

    private const int ResolveMaxVisited = 3000, ResolveMaxDepth = 25, ResolveMaxMs = 4000;

    private static Resolution Resolve(AutomationElement root, Selector selector, int maxMatches, Dictionary<int, int> sessionCache, int maxMs = ResolveMaxMs)
    {
        var cache = selector.TextContains is null ? IdentityMatchCache : TextMatchCache;
        var matches = new List<Match>();
        var seen = new HashSet<string>();
        var queue = new Queue<(AutomationElement Element, int[]? RuntimeId, int[] Path)>();
        int[]? rootId = RuntimeId(root);
        if (rootId is { Length: > 0 }) seen.Add(Key(rootId));
        queue.Enqueue((root, rootId, Array.Empty<int>()));
        bool complete = true;
        int visited = 0;
        var watch = Stopwatch.StartNew();
        while (queue.Count > 0)
        {
            if (visited >= ResolveMaxVisited || watch.ElapsedMilliseconds >= maxMs) { complete = false; break; }
            var current = queue.Dequeue();
            visited++;
            try
            {
                int[] runtimeId = current.RuntimeId ?? current.Element.GetRuntimeId() ?? Array.Empty<int>();
                if (current.RuntimeId is null && runtimeId.Length > 0 && !seen.Add(Key(runtimeId))) { visited--; continue; }
                var probe = current.Element.GetUpdatedCache(cache);
                var cached = probe.Cached;
                VerifyElementSession(cached.ProcessId, sessionCache);
                if (current.Path.Length > 0 && (selector.IncludeOffscreen || !cached.IsOffscreen) && SelectorMatches(probe, cached, selector))
                {
                    matches.Add(new Match(current.Element, runtimeId, current.Path));
                    // Enough matches to answer the caller, but the search stopped early, so it is not a completeness proof.
                    if (matches.Count >= maxMatches) return new Resolution(matches, false, visited);
                }
                if (current.Path.Length >= ResolveMaxDepth)
                {
                    if (Walker.GetFirstChild(current.Element) is not null) complete = false;
                    continue;
                }
                int index = 0;
                var siblings = new HashSet<string>();
                var child = Walker.GetFirstChild(current.Element);
                while (child is not null)
                {
                    int[]? id = RuntimeId(child);
                    string? key = id is { Length: > 0 } ? Key(id) : null;
                    // A provider that repeats a sibling may hide later siblings; stopping here means the search is incomplete.
                    if (key is not null && !siblings.Add(key)) { complete = false; break; }
                    if (key is null || seen.Add(key)) queue.Enqueue((child, id, current.Path.Append(index).ToArray()));
                    index++;
                    if (queue.Count + visited > ResolveMaxVisited) { complete = false; break; }
                    child = Walker.GetNextSibling(child);
                }
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
            {
                complete = false;
            }
        }
        return new Resolution(matches, complete, visited);
    }

    private static bool SelectorMatches(AutomationElement probe, AutomationElement.AutomationElementInformation cached, Selector s)
    {
        if (s.AutomationId is not null && !string.Equals(cached.AutomationId ?? "", s.AutomationId, StringComparison.Ordinal)) return false;
        if (s.Name is not null && !string.Equals(cached.Name ?? "", s.Name, StringComparison.Ordinal)) return false;
        if (s.NameContains is not null && !(cached.Name ?? "").Contains(s.NameContains, StringComparison.OrdinalIgnoreCase)) return false;
        if (s.Role is not null && !string.Equals(Role(cached.ControlType), s.Role, StringComparison.OrdinalIgnoreCase)) return false;
        if (s.TextContains is not null)
        {
            bool hit = (cached.Name ?? "").Contains(s.TextContains, StringComparison.OrdinalIgnoreCase);
            if (!hit && !cached.IsPassword && GetCachedBool(probe, AutomationElement.IsValuePatternAvailableProperty))
            {
                string? val = probe.GetCachedPropertyValue(ValuePattern.ValueProperty, true) as string;
                hit = !string.IsNullOrEmpty(val) && val.Contains(s.TextContains, StringComparison.OrdinalIgnoreCase);
            }
            if (!hit) return false;
        }
        return true;
    }

    private static JsonObject CandidateSummary(Match match)
    {
        var summary = new JsonObject();
        try
        {
            var info = match.Element.Current;
            summary["role"] = Role(info.ControlType);
            summary["name"] = Clip(info.Name, 120);
            summary["automationId"] = Clip(info.AutomationId, 128);
            var b = info.BoundingRectangle;
            if (!b.IsEmpty) summary["bounds"] = WindowAccess.RectangleJson(new Rectangle((int)b.X, (int)b.Y, Math.Max(0, (int)b.Width), Math.Max(0, (int)b.Height)));
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { summary["unavailable"] = true; }
        return summary;
    }

    private static JsonObject TargetSummary(JsonObject node) => new()
    {
        ["role"] = node.Str("role"), ["name"] = Clip(node.Str("name"), 120), ["automationId"] = node.Str("automationId"),
        ["bounds"] = node["bounds"]?.DeepClone()
    };

    private static JsonObject ActOk(string effect, JsonObject? target = null) =>
        new() { ["ok"] = true, ["effect"] = effect, ["target"] = target };

    private static JsonObject ActFail(string reason, string effect, string error, JsonObject? target = null, JsonArray? candidates = null)
    {
        var result = new JsonObject { ["ok"] = false, ["reason"] = reason, ["effect"] = effect, ["error"] = error, ["target"] = target };
        if (candidates is not null) result["candidates"] = candidates;
        return result;
    }

    /// <summary>Resolves the selector to exactly one control, or explains why it cannot.</summary>
    private static (Match? Match, JsonObject? Failure) ResolveUnique(AutomationElement root, Selector selector, Dictionary<int, int> sessionCache)
    {
        var resolution = Resolve(root, selector, 2, sessionCache);
        if (resolution.Matches.Count > 1)
            return (null, ActFail("ambiguous_target", "not_started", "More than one control matches the selector; add automationId, name or role to make it unique.",
                candidates: new JsonArray(resolution.Matches.Take(3).Select(m => (JsonNode)CandidateSummary(m)).ToArray())));
        if (resolution.Matches.Count == 0)
            return (null, resolution.Complete
                ? ActFail("target_not_found", "not_started", "No control in the window matches the selector.")
                : ActFail("target_unproven", "not_started", $"No match found, but the search could not cover the whole window ({resolution.Visited} controls visited)."));
        if (!resolution.Complete)
            return (null, ActFail("target_unproven", "not_started",
                $"One match found, but the search could not cover the whole window ({resolution.Visited} controls visited), so it is not proven unique.",
                CandidateSummary(resolution.Matches[0])));
        return (resolution.Matches[0], null);
    }

    /// <summary>
    /// The last check before an action is sent: the host's bound foreground window still holds the foreground and no
    /// modal dialog blocks the target window. Resolving can take seconds, so the host's own check is not enough.
    /// </summary>
    private static JsonObject? PreDispatchProblem(IntPtr handle, JsonObject request, JsonObject summary)
    {
        if (request["expectForeground"] is JsonObject expectedJson)
        {
            var expected = WindowTarget.FromJson(expectedJson);
            var fg = WindowAccess.ForegroundRoot();
            bool same = fg.ToInt64() == expected.Handle;
            if (same)
            {
                // The handle alone could have been reused by another process.
                try { same = WindowAccess.Identify(fg) == expected; }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { same = false; }
            }
            if (!same) return ActFail("window_changed", "not_started", "The foreground window changed while the target was being resolved.", summary);
        }
        if (WindowAccess.HasOwnedModalDialog(handle))
            return ActFail("modal_opened", "not_started", "A modal dialog blocks the target window.", summary);
        return null;
    }

    /// <summary>Whether the control at a screen point is the resolved control or one of its descendants.</summary>
    private static bool PointHitsTarget(System.Windows.Point point, int[] targetId)
    {
        AutomationElement? hit;
        try { hit = AutomationElement.FromPoint(point); }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { return false; }
        for (int depth = 0; hit is not null && depth < 32; depth++)
        {
            if ((RuntimeId(hit) ?? Array.Empty<int>()).SequenceEqual(targetId)) return true;
            try { hit = Walker.GetParent(hit); }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { return false; }
        }
        return false;
    }

    private sealed class FocusWatchState : IDisposable
    {
        public required long Id { get; init; }
        public required int[] ExpectedRuntimeId { get; init; }
        public required uint SessionId { get; init; }
        public required DateTime VerifiedUtc { get; init; }
        public required AutomationFocusChangedEventHandler Handler { get; init; }
        public readonly object Sync = new();
        public bool Closed;
        public int InFlight;
        public int Drifted;
        public readonly ManualResetEventSlim Drained = new(true);
        public void Dispose() => Drained.Dispose();
    }

    private static FocusWatchState? _focusWatch;
    private static long _nextFocusWatchId;
    private static int _workerDirty;

    /// <summary>True when a focus watch created by a verified start is still active in this session and recent.</summary>
    internal static bool HasFreshFocusWatch(long watchId)
    {
        var state = Volatile.Read(ref _focusWatch);
        if (watchId <= 0 || state is null || state.Id != watchId) return false;
        lock (state.Sync) { if (state.Closed) return false; }
        return state.SessionId == Session.ChildSession.CurrentSessionId()
            && (DateTime.UtcNow - state.VerifiedUtc).TotalSeconds < 60;
    }

    /// <summary>True once after a focus-changed listener failed to unregister or drain cleanly, so the worker should be retired.</summary>
    internal static bool ConsumeWorkerDirty() => Interlocked.Exchange(ref _workerDirty, 0) != 0;

    private static (bool RemoveFailed, bool Drained) CloseWatch(FocusWatchState state)
    {
        bool removeFailed = false;
        try { Automation.RemoveAutomationFocusChangedEventHandler(state.Handler); }
        catch { removeFailed = true; }
        lock (state.Sync) { state.Closed = true; }
        bool drained = state.Drained.Wait(300);
        if (drained) state.Dispose();
        if (removeFailed || !drained) Volatile.Write(ref _workerDirty, 1);
        return (removeFailed, drained);
    }

    /// <summary>Removes any active UIA focus-changed event handler on the worker's MTA thread.</summary>
    internal static void ClearFocusWatch()
    {
        var previous = Interlocked.Exchange(ref _focusWatch, null);
        if (previous is not null) CloseWatch(previous);
    }

    private static bool FocusedMatches(int[] expectedRuntimeId)
    {
        if (expectedRuntimeId.Length == 0) return false;
        AutomationElement? focused;
        try { focused = AutomationElement.FocusedElement; }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { return false; }
        if (focused is null) return false;
        try { VerifyElementSession(focused.Current.ProcessId, new Dictionary<int, int>()); }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { return false; }
        int[]? focusedId = RuntimeId(focused);
        return focusedId is { Length: > 0 } && focusedId.SequenceEqual(expectedRuntimeId);
    }

    /// <summary>
    /// Tracks keyboard focus on one resolved control's exact RuntimeId across a control-bound typing step:
    /// start resolves uniquely and installs a UIA focus-changed handler; check verifies neither observed drift
    /// nor current focus movement occurred; stop unregisters, waits for in-flight callbacks to drain, and verifies once more.
    /// </summary>
    public static JsonObject FocusWatch(JsonObject request)
    {
        string phase = request.Str("phase") ?? throw new ArgumentException("Missing focus watch phase.");
        switch (phase)
        {
            case "start":
            {
                ClearFocusWatch();
                var target = WindowTarget.FromJson(request.Obj("target") ?? throw new ArgumentException("Missing worker target."));
                var handle = WindowAccess.Verify(target);
                var root = AutomationElement.FromHandle(handle);
                var selector = Selector.From(request.Obj("control") ?? throw new ArgumentException("Missing control selector."));
                if (selector.Empty) return ActFail("invalid_selector", "not_started", "The control selector is empty.");
                var sessionCache = new Dictionary<int, int>();
                var (match, failure) = ResolveUnique(root, selector, sessionCache);
                if (failure is not null) return failure;
                int noText = 0;
                var node = Describe(match!.Element, match.RuntimeId, match.Path, null, ref noText, sessionCache);
                var summary = TargetSummary(node);
                if (node.Bool("password") == true)
                    return ActFail("password_control", "not_started", "Password controls require the user's direct interaction.", summary);
                if (PreDispatchProblem(handle, request, summary) is { } blocked) return blocked;
                if (match.RuntimeId.Length == 0)
                    return ActFail("focus_unverified", "not_started", "The target control has no runtime identity, so focus cannot be tracked while typing.", summary);
                if (!FocusedMatches(match.RuntimeId))
                {
                    var miss = ActOk("verified", summary);
                    miss["focused"] = false;
                    return miss;
                }
                int[] expectedId = match.RuntimeId.ToArray();
                long id = Interlocked.Increment(ref _nextFocusWatchId);
                FocusWatchState? state = null;
                AutomationFocusChangedEventHandler handler = (sender, _) =>
                {
                    var s = state;
                    if (s is null) return;
                    lock (s.Sync)
                    {
                        if (s.Closed) return;
                        s.InFlight++;
                        s.Drained.Reset();
                    }
                    try
                    {
                        if (sender is not AutomationElement el) { Volatile.Write(ref s.Drifted, 1); return; }
                        int[]? rid = RuntimeId(el);
                        if (rid is null || rid.Length == 0 || !rid.SequenceEqual(s.ExpectedRuntimeId))
                            Volatile.Write(ref s.Drifted, 1);
                    }
                    catch { Volatile.Write(ref s.Drifted, 1); }
                    finally
                    {
                        lock (s.Sync)
                        {
                            if (--s.InFlight == 0) s.Drained.Set();
                        }
                    }
                };
                state = new FocusWatchState
                {
                    Id = id, ExpectedRuntimeId = expectedId, SessionId = Session.ChildSession.CurrentSessionId(),
                    VerifiedUtc = DateTime.UtcNow, Handler = handler
                };
                try { Automation.AddAutomationFocusChangedEventHandler(handler); }
                catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
                {
                    state.Dispose();
                    return ActFail("focus_unverified", "not_started", $"Could not watch keyboard focus: {ex.Message}", summary);
                }
                // Drifted starts at 0 and only moves 0->1; never reset it after registration.
                Volatile.Write(ref _focusWatch, state);
                if (!FocusedMatches(expectedId) || Volatile.Read(ref state.Drifted) != 0)
                {
                    ClearFocusWatch();
                    var miss = ActOk("verified", summary);
                    miss["focused"] = false;
                    return miss;
                }
                var ok = ActOk("verified", summary);
                ok["focused"] = true;
                ok["watchId"] = id;
                return ok;
            }
            case "check":
            {
                long watchId = request["watchId"]?.GetValue<long>() ?? 0;
                var state = Volatile.Read(ref _focusWatch);
                bool active = false;
                if (state is not null && state.Id == watchId) lock (state.Sync) { active = !state.Closed; }
                if (!active)
                    return new JsonObject { ["ok"] = true, ["effect"] = "verified", ["focused"] = false, ["reason"] = "watch_lost" };
                if (Volatile.Read(ref state!.Drifted) != 0)
                    return new JsonObject { ["ok"] = true, ["effect"] = "verified", ["focused"] = false, ["reason"] = "focus_drifted" };
                bool stillFocused = FocusedMatches(state.ExpectedRuntimeId);
                bool drifted = Volatile.Read(ref state.Drifted) != 0;
                if (!stillFocused || drifted)
                    return new JsonObject { ["ok"] = true, ["effect"] = "verified", ["focused"] = false, ["reason"] = drifted ? "focus_drifted" : "focus_moved" };
                return new JsonObject { ["ok"] = true, ["effect"] = "verified", ["focused"] = true };
            }
            case "stop":
            {
                long watchId = request["watchId"]?.GetValue<long>() ?? 0;
                var state = Interlocked.Exchange(ref _focusWatch, null);
                if (state is null)
                    return new JsonObject { ["ok"] = true, ["effect"] = "verified", ["focused"] = false, ["reason"] = "watch_lost" };
                bool matched = state.Id == watchId;
                // Unregister, fence new callbacks, and wait for in-flight callbacks before reading final Drifted.
                var (removeFailed, drained) = CloseWatch(state);
                if (!matched)
                    return new JsonObject { ["ok"] = true, ["effect"] = "verified", ["focused"] = false, ["reason"] = "watch_lost" };
                if (!drained)
                    return new JsonObject { ["ok"] = true, ["effect"] = "verified", ["focused"] = false, ["reason"] = "watch_unverified" };
                bool drifted = Volatile.Read(ref state.Drifted) != 0;
                bool stillFocused = !drifted && FocusedMatches(state.ExpectedRuntimeId);
                var done = new JsonObject { ["ok"] = true, ["effect"] = "verified", ["focused"] = stillFocused && !drifted };
                if (drifted) done["reason"] = "focus_drifted";
                else if (!stillFocused) done["reason"] = "focus_moved";
                if (removeFailed) done["_recycleWorker"] = true;
                return done;
            }
            default:
                return ActFail("invalid_step", "not_started", $"Unknown focus watch phase '{phase}'.");
        }
    }

    /// <summary>One seat_act UIA step: invoke, set_value, set_toggle, select, expand, collapse, focus, point or focus_check.</summary>
    public static JsonObject ActStep(WindowTarget target, JsonObject request)
    {
        var handle = WindowAccess.Verify(target);
        var root = AutomationElement.FromHandle(handle);
        var selector = Selector.From(request.Obj("control") ?? throw new ArgumentException("Missing control selector."));
        if (selector.Empty) return ActFail("invalid_selector", "not_started", "The control selector is empty.");
        string step = request.Str("step") ?? throw new ArgumentException("Missing step.");
        var sessionCache = new Dictionary<int, int>();
        var (match, failure) = ResolveUnique(root, selector, sessionCache);
        if (failure is not null) return failure;
        int noText = 0;
        var node = Describe(match!.Element, match.RuntimeId, match.Path, null, ref noText, sessionCache);
        var summary = TargetSummary(node);
        if (node.Bool("password") == true) return ActFail("password_control", "not_started", "Password controls require the user's direct interaction.", summary);
        var element = match.Element;
        bool Offered(string action) => node["actions"] is JsonArray offered && offered.Any(v => v?.GetValue<string>() == action);

        if (step == "focus_check")
        {
            var ok = ActOk("verified", summary);
            ok["focused"] = FocusedMatches(match.RuntimeId);
            return ok;
        }
        if (node.Bool("enabled") != true) return ActFail("target_disabled", "not_started", "The control is disabled.", summary);
        if (step == "point")
        {
            if (node.Bool("offscreen") == true) return ActFail("no_clickable_point", "not_started", "The control is offscreen.", summary);
            if (!element.TryGetClickablePoint(out var point))
                return ActFail("no_clickable_point", "not_started", "The control has no clickable point (it may be covered or clipped).", summary);
            if (!PointHitsTarget(point, match.RuntimeId))
                return ActFail("target_obscured", "not_started", "Another control covers the target's clickable point.", summary);
            var ok = ActOk("verified", summary);
            ok["x"] = (int)Math.Round(point.X);
            ok["y"] = (int)Math.Round(point.Y);
            return ok;
        }

        string? required = step switch
        {
            "invoke" => "invoke", "set_value" => "set_value", "set_toggle" => "toggle", "select" => "select",
            "expand" => "expand", "collapse" => "collapse", "focus" => "focus", _ => null
        };
        if (required is null) return ActFail("invalid_step", "not_started", $"Unknown UIA step '{step}'.", summary);
        if (!Offered(required)) return ActFail("action_not_offered", "not_started", $"The control does not offer '{required}'.", summary);

        T Pattern<T>(AutomationPattern id) where T : class => element.TryGetCurrentPattern(id, out var value) ? (T)value : throw Stale();
        // Checked again right before each side effect: resolving and pattern lookups can take a while.
        JsonObject? Gate() => PreDispatchProblem(handle, request, summary);
        bool dispatched = false;
        try
        {
            WindowAccess.Verify(target);
            if (PreDispatchProblem(handle, request, summary) is { } blocked) return blocked;
            switch (step)
            {
                case "invoke":
                {
                    var pattern = Pattern<InvokePattern>(InvokePattern.Pattern);
                    if (Gate() is { } blockedInvoke) return blockedInvoke;
                    dispatched = true;
                    pattern.Invoke();
                    return ActOk("dispatched", summary);
                }
                case "set_value":
                {
                    var pattern = Pattern<ValuePattern>(ValuePattern.Pattern);
                    string value = request.Str("value") ?? "";
                    if (Gate() is { } blockedValue) return blockedValue;
                    dispatched = true;
                    JsonObject result;
                    // SetValue throws only after sending, when the control still shows its old value.
                    try { result = SetValue(pattern, value, node.Str("role") == "ComboBox"); }
                    catch (InvalidOperationException ex) { return ActFail("verification_failed", "dispatched", ex.Message, summary); }
                    switch (result.Str("readback"))
                    {
                        case "exact": return ActOk("verified", summary);
                        case "unavailable":
                            return ActFail("readback_unavailable", "effect_unknown", "The value was sent, but the control could not be read back.", summary);
                        case "changed" when request.Bool("allowReformat") == true:
                        {
                            // Accepted on request, not verified as equivalent.
                            var ok = ActOk("dispatched", summary);
                            ok["reformatted"] = true;
                            ok["readbackLength"] = (result.Str("value") ?? "").Length;
                            return ok;
                        }
                        default:
                        {
                            var mismatch = ActFail("value_mismatch", "dispatched",
                                "The control changed the value it was given; pass allowReformat=true if a reformatted value is acceptable.", summary);
                            mismatch["readbackLength"] = (result.Str("value") ?? "").Length;
                            return mismatch;
                        }
                    }
                }
                case "set_toggle":
                {
                    var pattern = Pattern<TogglePattern>(TogglePattern.Pattern);
                    var wanted = request.Bool("state") == true ? ToggleState.On : ToggleState.Off;
                    var state = pattern.Current.ToggleState;
                    if (state == wanted)
                    {
                        var same = ActOk("verified", summary);
                        same["unchanged"] = true;
                        return same;
                    }
                    // Send once, then only read. A second toggle is sent only after the first is seen to have moved the
                    // control into a different (intermediate) state; a slow provider never causes a repeat.
                    for (int sent = 0; sent < 2; sent++)
                    {
                        var before = pattern.Current.ToggleState;
                        if (before == wanted) return ActOk("verified", summary);
                        if (Gate() is { } blockedToggle)
                            return sent == 0 ? blockedToggle : ActFail(blockedToggle.Str("reason")!, "dispatched", "The first toggle was sent; the second was withheld: " + blockedToggle.Str("error"), summary);
                        dispatched = true;
                        pattern.Toggle();
                        if (!WaitFor(() => pattern.Current.ToggleState != before, 700))
                            return ActFail("verification_failed", "effect_unknown", "Toggle was sent, but the control did not report a new state.", summary);
                        if (pattern.Current.ToggleState == wanted) return ActOk("verified", summary);
                    }
                    return ActFail("verification_failed", "dispatched", $"The control is {pattern.Current.ToggleState}, not {wanted}.", summary);
                }
                case "select":
                {
                    var pattern = Pattern<SelectionItemPattern>(SelectionItemPattern.Pattern);
                    if (Gate() is { } blockedSelect) return blockedSelect;
                    dispatched = true;
                    pattern.Select();
                    return WaitFor(() => pattern.Current.IsSelected, 500)
                        ? ActOk("verified", summary)
                        : ActFail("verification_failed", "dispatched", "Select was sent, but the item does not report being selected.", summary);
                }
                case "expand":
                case "collapse":
                {
                    var pattern = Pattern<ExpandCollapsePattern>(ExpandCollapsePattern.Pattern);
                    if (Gate() is { } blockedExpand) return blockedExpand;
                    dispatched = true;
                    if (step == "expand") pattern.Expand(); else pattern.Collapse();
                    var wantState = step == "expand" ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
                    return WaitFor(() => pattern.Current.ExpandCollapseState == wantState, 500)
                        ? ActOk("verified", summary)
                        : ActFail("verification_failed", "dispatched", $"{step} was sent, but the control is not {wantState}.", summary);
                }
                case "focus":
                {
                    if (Gate() is { } blockedFocus) return blockedFocus;
                    dispatched = true;
                    element.SetFocus();
                    return WaitFor(() => element.Current.HasKeyboardFocus, 300)
                        ? ActOk("verified", summary)
                        : ActFail("verification_failed", "dispatched", "Focus was requested, but the control does not report keyboard focus.", summary);
                }
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
        {
            return ActFail("step_failed", dispatched ? "effect_unknown" : "not_started", ex.Message, summary);
        }
        return ActFail("invalid_step", "not_started", $"Unknown UIA step '{step}'.", summary);
    }

    private static bool? Enabled(Match match)
    {
        try { return match.Element.Current.IsEnabled; }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { return null; }
    }

    private static bool WaitFor(Func<bool> condition, int milliseconds)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            try { if (condition()) return true; }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { return false; }
            if (watch.ElapsedMilliseconds >= milliseconds) return false;
            Thread.Sleep(50);
        }
    }

    private sealed record ControlReadout(bool Password, Dictionary<string, object> Raw, List<string> Unavailable);

    private static ControlReadout ReadControlState(AutomationElement el, IReadOnlyCollection<string> fields)
    {
        var raw = new Dictionary<string, object>(StringComparer.Ordinal);
        var unavailable = new List<string>();
        // Use ignoreDefaultValue=true so NotSupported is never confused with false/empty string.
        // Password check runs first; if IsPassword cannot be confirmed false, refuse all readback.
        try
        {
            object pwVal = el.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty, true);
            if (pwVal is true) return new ControlReadout(true, raw, unavailable);
            if (pwVal is not false)
            {
                unavailable.AddRange(fields);
                return new ControlReadout(false, raw, unavailable);
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
        {
            unavailable.AddRange(fields);
            return new ControlReadout(false, raw, unavailable);
        }

        foreach (string field in fields)
        {
            try
            {
                switch (field)
                {
                    case "name":
                        if (el.GetCurrentPropertyValue(AutomationElement.NameProperty, true) is string name) raw[field] = name;
                        else unavailable.Add(field);
                        break;
                    case "value":
                        if (el.GetCurrentPropertyValue(ValuePattern.ValueProperty, true) is string val) raw[field] = val;
                        else unavailable.Add(field);
                        break;
                    case "enabled":
                        if (el.GetCurrentPropertyValue(AutomationElement.IsEnabledProperty, true) is bool enabled) raw[field] = enabled;
                        else unavailable.Add(field);
                        break;
                    case "toggleState":
                        if (el.GetCurrentPropertyValue(TogglePattern.ToggleStateProperty, true) is ToggleState toggle) raw[field] = toggle.ToString();
                        else unavailable.Add(field);
                        break;
                    case "selected":
                        if (el.GetCurrentPropertyValue(SelectionItemPattern.IsSelectedProperty, true) is bool selected) raw[field] = selected;
                        else unavailable.Add(field);
                        break;
                    case "expandState":
                        if (el.GetCurrentPropertyValue(ExpandCollapsePattern.ExpandCollapseStateProperty, true) is ExpandCollapseState expand) raw[field] = expand.ToString();
                        else unavailable.Add(field);
                        break;
                    case "focused":
                        if (el.GetCurrentPropertyValue(AutomationElement.HasKeyboardFocusProperty, true) is bool focused) raw[field] = focused;
                        else unavailable.Add(field);
                        break;
                    default:
                        unavailable.Add(field);
                        break;
                }
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
            {
                unavailable.Add(field);
            }
        }
        return new ControlReadout(false, raw, unavailable);
    }

    internal static bool ExpectMatches(JsonObject expect, Dictionary<string, object> raw)
    {
        foreach (var (key, node) in expect)
        {
            if (!raw.TryGetValue(key, out var actual)) return false;
            switch (key)
            {
                case "name":
                case "value":
                case "toggleState":
                case "expandState":
                    if (actual is not string actualStr || !string.Equals(actualStr, node?.GetValue<string>(), StringComparison.Ordinal))
                        return false;
                    break;
                case "enabled":
                case "selected":
                case "focused":
                    if (actual is not bool actualBool || actualBool != node?.GetValue<bool>())
                        return false;
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    internal static JsonObject ActualJson(Dictionary<string, object> raw, IEnumerable<string> fields)
    {
        const int MaxFieldChars = 1000;
        var actual = new JsonObject();
        bool truncated = false;
        foreach (string field in fields)
        {
            if (!raw.TryGetValue(field, out var val)) continue;
            if (val is string s)
            {
                if (s.Length > MaxFieldChars)
                {
                    actual[field] = s[..MaxFieldChars];
                    truncated = true;
                }
                else actual[field] = s;
            }
            else if (val is bool b) actual[field] = b;
        }
        if (truncated) actual["truncated"] = true;
        return actual;
    }

    /// <summary>
    /// Waits inside the worker for a control state: exists, missing, enabled or disabled, with optional structured
    /// readback (<c>read</c>) and exact assertions (<c>expect</c>). Pure polling with adaptive backoff; "missing" needs a
    /// complete search, so a slow or failing provider never reads as the control having gone. exists, enabled and
    /// disabled need the selector to match exactly one control (proven by a complete search), the same uniqueness rule
    /// as actions. Assertions are evaluated against raw unclipped values (with NotSupported distinct from empty string)
    /// after unique resolution; password controls refuse readback and assertions.
    /// </summary>
    public static JsonObject WaitControl(WindowTarget target, JsonObject request)
    {
        var selector = Selector.From(request.Obj("control") ?? throw new ArgumentException("Missing control selector."));
        if (selector.Empty) return ActFail("invalid_selector", "not_started", "The control selector is empty.");
        string state = request.Str("state") ?? "exists";
        int waitMs = Math.Clamp(request.Int("waitMs") ?? 10_000, 0, 25_000);
        var expect = request.Obj("expect");
        var readFields = new List<string>();
        var fieldSet = new HashSet<string>(StringComparer.Ordinal);
        if (request["read"] is JsonArray readArr)
            foreach (var item in readArr)
                if (item?.GetValue<string>() is { } f && fieldSet.Add(f)) readFields.Add(f);
        if (expect is not null)
            foreach (var (k, _) in expect)
                if (fieldSet.Add(k)) readFields.Add(k);
        if (state == "missing" && readFields.Count > 0)
            return ActFail("invalid_step", "not_started", "expect and read cannot be used with state=missing.");

        // Read enabled in the same ReadControlState call whenever state=enabled/disabled is combined with read/expect,
        // so base-state verification and actual.enabled can never disagree within one poll.
        bool needEnabledForState = state is "enabled" or "disabled";
        var internalFields = new List<string>(readFields);
        if (needEnabledForState && readFields.Count > 0 && !fieldSet.Contains("enabled")) internalFields.Add("enabled");

        int[] backoff = { 100, 150, 250 };
        var watch = Stopwatch.StartNew();
        int attempt = 0, lastCount = 0;
        bool lastComplete = false;
        bool lastAssertionFailed = false;
        bool hasPriorAttempt = false;
        JsonObject? lastActual = null;
        JsonObject? lastTarget = null;
        List<string>? lastUnavailable = null;
        bool ranOnce = false;
        while (true)
        {
            long elapsed = watch.ElapsedMilliseconds;
            if (ranOnce && elapsed >= waitMs) break;
            ranOnce = true;

            IntPtr handle;
            try { handle = WindowAccess.Verify(target); }
            catch (InvalidOperationException ex) { return ActFail("window_closed", "failed", ex.Message); }
            var root = AutomationElement.FromHandle(handle);
            int remainingMs = (int)Math.Max(1, waitMs - elapsed);
            var resolution = Resolve(root, selector, 2, new Dictionary<int, int>(), Math.Min(ResolveMaxMs, remainingMs));
            int curCount = resolution.Matches.Count;
            bool curComplete = resolution.Complete;
            bool curAssertionFailed = false;
            JsonObject? curActual = null;
            JsonObject? curTarget = null;
            List<string>? curUnavailable = null;

            Match? unique = curCount == 1 && curComplete ? resolution.Matches[0] : null;
            bool satisfied;
            if (state == "missing")
            {
                satisfied = curCount == 0 && curComplete;
            }
            else if (unique is null)
            {
                satisfied = false;
            }
            else if (readFields.Count == 0)
            {
                satisfied = !needEnabledForState || Enabled(unique) == (state == "enabled");
                curTarget = CandidateSummary(unique);
            }
            else
            {
                // Password check happens inside ReadControlState before any summary (which includes Name) is built.
                var readout = ReadControlState(unique.Element, internalFields);
                if (readout.Password)
                {
                    var pw = ActFail("password_control", "failed", "Password controls cannot be read back or asserted.");
                    pw["waitedMs"] = watch.ElapsedMilliseconds;
                    return pw;
                }
                curTarget = CandidateSummary(unique);
                curActual = ActualJson(readout.Raw, readFields);
                var requestedUnavailable = readout.Unavailable.Where(fieldSet.Contains).ToList();
                if (needEnabledForState)
                {
                    if (!readout.Raw.TryGetValue("enabled", out var enObj) || enObj is not bool isEn)
                    {
                        curUnavailable = requestedUnavailable.Count > 0 ? requestedUnavailable : new List<string> { "enabled" };
                        satisfied = false;
                    }
                    else if (isEn != (state == "enabled"))
                    {
                        satisfied = false;
                    }
                    else if (requestedUnavailable.Count > 0)
                    {
                        curUnavailable = requestedUnavailable;
                        satisfied = false;
                    }
                    else if (expect is not null && !ExpectMatches(expect, readout.Raw))
                    {
                        curAssertionFailed = true;
                        satisfied = false;
                    }
                    else satisfied = true;
                }
                else if (requestedUnavailable.Count > 0)
                {
                    curUnavailable = requestedUnavailable;
                    satisfied = false;
                }
                else if (expect is not null && !ExpectMatches(expect, readout.Raw))
                {
                    curAssertionFailed = true;
                    satisfied = false;
                }
                else satisfied = true;
            }

            // Judge against completion time, so a slow search that finishes after waitMs never succeeds late.
            long finishedAt = watch.ElapsedMilliseconds;
            if (satisfied && finishedAt <= waitMs)
            {
                var ok = ActOk("verified", curTarget);
                ok["state"] = state;
                ok["waitedMs"] = finishedAt;
                if (curActual is not null) ok["actual"] = curActual;
                return ok;
            }
            // Do not let an overtime incomplete search overwrite prior valid failure evidence (such as assertion_failed + actual).
            if (finishedAt <= waitMs || !hasPriorAttempt)
            {
                hasPriorAttempt = true;
                lastCount = curCount;
                lastComplete = curComplete;
                lastTarget = curTarget;
                lastActual = curActual;
                lastUnavailable = curUnavailable;
                lastAssertionFailed = curAssertionFailed;
            }
            long left = waitMs - finishedAt;
            if (left <= 0) break;
            int sleepMs = (int)Math.Min(left, backoff[Math.Min(attempt++, backoff.Length - 1)]);
            Thread.Sleep(sleepMs);
            if (sleepMs >= left) break;
        }

        long finalMs = watch.ElapsedMilliseconds;
        string reason;
        string message;
        if (state != "missing" && lastCount > 1)
        {
            reason = "ambiguous_target";
            message = $"The control selector matched {lastCount} controls within {waitMs} ms; narrow it to a single control.";
        }
        else if (state != "missing" && lastCount == 1 && !lastComplete)
        {
            reason = "target_unproven";
            message = $"One match was found within {waitMs} ms, but the search did not complete, so uniqueness was not proven.";
        }
        else if (lastUnavailable is { Count: > 0 })
        {
            reason = "readback_unavailable";
            message = $"The control was found, but required field(s) ({string.Join(", ", lastUnavailable)}) could not be read within {waitMs} ms.";
        }
        else if (lastAssertionFailed)
        {
            reason = "assertion_failed";
            message = $"The control was found within {waitMs} ms, but its state did not match expect.";
        }
        else
        {
            reason = "condition_timeout";
            message = $"The control did not reach '{state}' within {waitMs} ms (last check: {lastCount} match(es), search {(lastComplete ? "complete" : "incomplete")}"
                + (state != "missing" ? "; the selector must match exactly one control)." : ").");
        }
        var failed = ActFail(reason, "failed", message, lastTarget);
        failed["waitedMs"] = finalMs;
        if (lastActual is not null && lastActual.Count > 0) failed["actual"] = lastActual;
        if (lastUnavailable is { Count: > 0 })
            failed["unavailableFields"] = new JsonArray(lastUnavailable.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray());
        return failed;
    }
}
