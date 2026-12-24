using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using Anode.Core.Bridge;

namespace Anode.Core.Desktop;

/// <summary>Runs only in a disposable MTA worker inside the verified child session.</summary>
internal static partial class AccessibilityReader
{
    private static readonly TreeWalker Walker = TreeWalker.ControlViewWalker;
    private static readonly (AutomationProperty Available, AutomationPattern Pattern, string[] Actions)[] Patterns =
    {
        (AutomationElement.IsInvokePatternAvailableProperty, InvokePattern.Pattern, new[] { "invoke" }),
        (AutomationElement.IsValuePatternAvailableProperty, ValuePattern.Pattern, new[] { "set_value" }),
        (AutomationElement.IsTogglePatternAvailableProperty, TogglePattern.Pattern, new[] { "toggle" }),
        (AutomationElement.IsSelectionItemPatternAvailableProperty, SelectionItemPattern.Pattern, new[] { "select" }),
        (AutomationElement.IsExpandCollapsePatternAvailableProperty, ExpandCollapsePattern.Pattern, new[] { "expand", "collapse" }),
        (AutomationElement.IsScrollItemPatternAvailableProperty, ScrollItemPattern.Pattern, new[] { "scroll_into_view" }),
        (AutomationElement.IsScrollPatternAvailableProperty, ScrollPattern.Pattern, new[] { "scroll" }),
        (AutomationElement.IsRangeValuePatternAvailableProperty, RangeValuePattern.Pattern, new[] { "set_range" })
    };

    private static readonly CacheRequest DescribeCache = BuildDescribeCache();
    private static readonly CacheRequest IdentityMatchCache = BuildMatchCache(includeValue: false);
    private static readonly CacheRequest TextMatchCache = BuildMatchCache(includeValue: true);

    private static CacheRequest BuildDescribeCache()
    {
        var cache = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        foreach (var property in new[]
        {
            AutomationElement.NameProperty, AutomationElement.ControlTypeProperty, AutomationElement.AutomationIdProperty,
            AutomationElement.ClassNameProperty, AutomationElement.IsEnabledProperty, AutomationElement.IsOffscreenProperty,
            AutomationElement.IsKeyboardFocusableProperty, AutomationElement.HasKeyboardFocusProperty,
            AutomationElement.IsPasswordProperty, AutomationElement.BoundingRectangleProperty, AutomationElement.ProcessIdProperty,
            AutomationElement.IsInvokePatternAvailableProperty, AutomationElement.IsValuePatternAvailableProperty,
            AutomationElement.IsTextPatternAvailableProperty, AutomationElement.IsTogglePatternAvailableProperty,
            AutomationElement.IsSelectionItemPatternAvailableProperty, AutomationElement.IsExpandCollapsePatternAvailableProperty,
            AutomationElement.IsScrollItemPatternAvailableProperty, AutomationElement.IsScrollPatternAvailableProperty,
            AutomationElement.IsRangeValuePatternAvailableProperty,
            ValuePattern.IsReadOnlyProperty, ValuePattern.ValueProperty,
            TogglePattern.ToggleStateProperty,
            SelectionItemPattern.IsSelectedProperty,
            ExpandCollapsePattern.ExpandCollapseStateProperty,
            RangeValuePattern.ValueProperty, RangeValuePattern.MinimumProperty, RangeValuePattern.MaximumProperty,
            RangeValuePattern.SmallChangeProperty, RangeValuePattern.LargeChangeProperty, RangeValuePattern.IsReadOnlyProperty,
            ScrollPattern.HorizontallyScrollableProperty, ScrollPattern.VerticallyScrollableProperty,
            ScrollPattern.HorizontalScrollPercentProperty, ScrollPattern.VerticalScrollPercentProperty
        }) cache.Add(property);
        foreach (var pattern in new[]
        {
            ValuePattern.Pattern, TogglePattern.Pattern, SelectionItemPattern.Pattern,
            ExpandCollapsePattern.Pattern, RangeValuePattern.Pattern, ScrollPattern.Pattern
        }) cache.Add(pattern);
        return cache;
    }

    private static CacheRequest BuildMatchCache(bool includeValue)
    {
        var cache = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        foreach (var property in new[]
        {
            AutomationElement.NameProperty, AutomationElement.ControlTypeProperty, AutomationElement.AutomationIdProperty,
            AutomationElement.IsOffscreenProperty, AutomationElement.IsPasswordProperty, AutomationElement.ProcessIdProperty
        }) cache.Add(property);
        if (includeValue)
        {
            cache.Add(AutomationElement.IsValuePatternAvailableProperty);
            cache.Add(ValuePattern.ValueProperty);
            cache.Add(ValuePattern.Pattern);
        }
        return cache;
    }

    public static JsonObject Observe(WindowTarget target, JsonObject request)
    {
        var root = AutomationElement.FromHandle(WindowAccess.Verify(target));
        int maximum = request.Int("maxElements") ?? 200;
        int depthLimit = request.Int("maxDepth") ?? 8;
        int textBudget = request.Int("maxTextChars") ?? 6000;
        bool offscreen = request.Bool("includeOffscreen") ?? false;
        var elements = new JsonArray();
        var warnings = new JsonArray();
        var watch = Stopwatch.StartNew();
        var sessionCache = new Dictionary<int, int>();
        // An app can list the same control twice in its tree, even below itself (Chrome appeared to while a <select> list
        // was open). Walking it again would repeat its whole subtree until the budget ran out, so a control with a runtime
        // ID already queued is skipped. Its index still counts, so the paths seat_element follows stay right.
        var seen = new HashSet<string>();
        int repeated = 0;
        var queue = new Queue<(AutomationElement Element, int[]? RuntimeId, int[] Path, string? Parent)>();
        int[]? rootId = RuntimeId(root);
        if (rootId is { Length: > 0 }) seen.Add(Key(rootId));
        queue.Enqueue((root, rootId, Array.Empty<int>(), null));
        bool truncated = false;
        int visited = 0;
        while (queue.Count > 0 && visited < maximum && watch.ElapsedMilliseconds < 4000)
        {
            var current = queue.Dequeue();
            visited++;
            JsonObject? node = null;
            string? key = current.RuntimeId is { Length: > 0 } queued ? Key(queued) : null;
            try
            {
                // A runtime ID that couldn't be read when queued is read again here, and its failure reported.
                int[] runtimeId = current.RuntimeId ?? current.Element.GetRuntimeId() ?? Array.Empty<int>();
                if (current.RuntimeId is null && runtimeId.Length > 0 && !seen.Add(Key(runtimeId)))
                {
                    visited--;
                    repeated++;
                    continue;
                }
                if (runtimeId.Length > 0) key = Key(runtimeId);
                node = Describe(current.Element, runtimeId, current.Path, current.Parent, ref textBudget, sessionCache);
                string? parent = current.Parent;
                if (offscreen || node.Bool("offscreen") != true || current.Path.Length == 0)
                {
                    node["id"] = "e" + elements.Count;
                    parent = node.Str("id");
                    elements.Add(node);
                }
                if (current.Path.Length >= depthLimit) { truncated = true; continue; }
                int index = 0;
                var siblings = new HashSet<string>();
                var child = Walker.GetFirstChild(current.Element);
                while (child is not null && queue.Count + visited < maximum && watch.ElapsedMilliseconds < 4000)
                {
                    int[]? id = RuntimeId(child);
                    string? childKey = id is { Length: > 0 } ? Key(id) : null;
                    // A list of children that comes back to one it already gave has no more to give; repeats take no
                    // budget, so only this stops it.
                    if (childKey is not null && !siblings.Add(childKey)) { child = null; break; }
                    if (childKey is not null && !seen.Add(childKey)) repeated++;
                    else queue.Enqueue((child, id, current.Path.Append(index).ToArray(), parent));
                    index++;
                    child = Walker.GetNextSibling(child);
                }
                if (child is not null) truncated = true;
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                // A control that couldn't be described lets a copy of it listed later be described instead.
                if (node is null && key is not null) seen.Remove(key);
                if (warnings.Count < 3) warnings.Add("A control changed or did not expose readable accessibility information.");
            }
        }
        truncated |= queue.Count > 0;
        var result = new JsonObject
        {
            ["window"] = WindowAccess.Describe(target), ["elements"] = elements,
            ["truncated"] = truncated, ["warnings"] = warnings,
            ["observedAt"] = DateTime.UtcNow.ToString("o"), ["elapsedMs"] = watch.ElapsedMilliseconds
        };
        // Not a warning: nothing was hidden, and seat_wait's "missing" needs a tree without warnings.
        if (repeated > 0) result["skippedRepeats"] = repeated;
        return result;
    }

    /// <summary>
    /// Targeted control lookup: filters using lightweight cached properties first and describes only matches,
    /// returning a compact observation snapshot usable with seat_element, seat_read or seat_fill.
    /// </summary>
    public static JsonObject Find(WindowTarget target, JsonObject request)
    {
        var root = AutomationElement.FromHandle(WindowAccess.Verify(target));
        string? wantedAutomationId = request.Str("automationId");
        string? wantedRole = request.Str("role");
        string? nameContains = request.Str("nameContains");
        string? textContains = request.Str("textContains");
        int limit = request.Int("limit") ?? 20;
        int depthLimit = request.Int("maxDepth") ?? 10;
        int maxVisited = request.Int("maxVisited") ?? 1000;
        bool offscreen = request.Bool("includeOffscreen") ?? false;
        int textBudget = request.Int("maxTextChars") ?? 6000;

        var elements = new JsonArray();
        var warnings = new JsonArray();
        var watch = Stopwatch.StartNew();
        var sessionCache = new Dictionary<int, int>();
        var seen = new HashSet<string>();
        var queue = new Queue<(AutomationElement Element, int[]? RuntimeId, int[] Path)>();
        int[]? rootId = RuntimeId(root);
        if (rootId is { Length: > 0 }) seen.Add(Key(rootId));
        queue.Enqueue((root, rootId, Array.Empty<int>()));
        int visited = 0;
        bool truncated = false;

        while (queue.Count > 0 && elements.Count < limit && visited < maxVisited && watch.ElapsedMilliseconds < 4000)
        {
            var current = queue.Dequeue();
            visited++;
            try
            {
                int[] runtimeId = current.RuntimeId ?? current.Element.GetRuntimeId() ?? Array.Empty<int>();
                if (current.RuntimeId is null && runtimeId.Length > 0 && !seen.Add(Key(runtimeId)))
                {
                    visited--;
                    continue;
                }
                var probe = current.Element.GetUpdatedCache(textContains is null ? IdentityMatchCache : TextMatchCache);
                var cached = probe.Cached;
                VerifyElementSession(cached.ProcessId, sessionCache);
                bool visibleMatch = offscreen || !cached.IsOffscreen;
                if (visibleMatch && Matches(probe, cached, wantedAutomationId, wantedRole, nameContains, textContains))
                {
                    var node = Describe(current.Element, runtimeId, current.Path, null, ref textBudget, sessionCache);
                    node["id"] = "e" + elements.Count;
                    elements.Add(node);
                    // The limit is reached: expanding this control's children would only cost UIA round trips.
                    if (elements.Count >= limit) { truncated = true; break; }
                }
                if (current.Path.Length >= depthLimit) { truncated = true; continue; }
                int index = 0;
                var siblings = new HashSet<string>();
                var child = Walker.GetFirstChild(current.Element);
                while (child is not null && queue.Count + visited < maxVisited && watch.ElapsedMilliseconds < 4000)
                {
                    int[]? id = RuntimeId(child);
                    string? childKey = id is { Length: > 0 } ? Key(id) : null;
                    if (childKey is not null && !siblings.Add(childKey)) { child = null; break; }
                    if (childKey is null || seen.Add(childKey))
                        queue.Enqueue((child, id, current.Path.Append(index).ToArray()));
                    index++;
                    child = Walker.GetNextSibling(child);
                }
                if (child is not null) truncated = true;
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                if (warnings.Count < 3) warnings.Add("A control changed or did not expose readable accessibility information.");
            }
        }
        truncated |= queue.Count > 0;
        return new JsonObject
        {
            ["window"] = WindowAccess.Describe(target),
            ["elements"] = elements,
            ["totalVisited"] = visited,
            ["truncated"] = truncated,
            ["warnings"] = warnings,
            ["observedAt"] = DateTime.UtcNow.ToString("o"),
            ["elapsedMs"] = watch.ElapsedMilliseconds
        };
    }

    /// <summary>Direct live read of specific previously observed controls without walking the full window tree.</summary>
    public static JsonObject Read(WindowTarget target, JsonArray references, JsonObject request)
    {
        var root = AutomationElement.FromHandle(WindowAccess.Verify(target));
        int textBudget = request.Int("maxTextChars") ?? 6000;
        var watch = Stopwatch.StartNew();
        var sessionCache = new Dictionary<int, int>();
        var items = new JsonArray();

        foreach (var reference in references.OfType<JsonObject>())
        {
            string id = reference.Str("id") ?? "";
            try
            {
                var (element, runtimeId) = ResolveVerified(root, reference, sessionCache);
                var path = reference["path"]!.AsArray().Select(v => v!.GetValue<int>()).ToArray();
                var node = Describe(element, runtimeId, path, null, ref textBudget, sessionCache);
                node["id"] = id;
                node["stale"] = false;
                node.Remove("path"); node.Remove("runtimeId"); node.Remove("processId");
                items.Add(node);
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                items.Add(new JsonObject { ["id"] = id, ["stale"] = true, ["error"] = ex.Message });
            }
        }
        return new JsonObject
        {
            ["window"] = WindowAccess.Describe(target),
            ["read"] = items,
            ["elapsedMs"] = watch.ElapsedMilliseconds
        };
    }

    /// <summary>
    /// Executes multiple control actions in one supervised worker inside the verified seat window.
    /// Re-verifies identity before each step, optionally checks readback and stops immediately on modal dialogs or errors.
    /// </summary>
    public static JsonObject Fill(WindowTarget target, JsonArray items, JsonObject request)
    {
        var rootHandle = WindowAccess.Verify(target);
        var root = AutomationElement.FromHandle(rootHandle);
        bool verify = request.Bool("verify") ?? true;
        bool stopOnModal = request.Bool("stopOnModal") ?? true;
        int budgetMs = request.Int("budgetMs") ?? Math.Min(28_000, Math.Max(8_000, items.Count * 2200));
        var watch = Stopwatch.StartNew();
        var sessionCache = new Dictionary<int, int>();
        var results = new JsonArray();

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i]!.AsObject();
            string elementId = item.Str("elementId") ?? "";
            string action = item.Str("action") ?? "set_value";
            var reference = item.Obj("element") ?? throw new ArgumentException($"Missing element reference at step {i}.");

            if (watch.ElapsedMilliseconds >= budgetMs)
            {
                return StopBatch(items.Count, i, results, watch.ElapsedMilliseconds, "budget_exhausted",
                    $"Batch time budget ({budgetMs} ms) exhausted before step {i} ({elementId}). Inspect before continuing.");
            }
            if (stopOnModal && WindowAccess.HasOwnedModalDialog(rootHandle))
            {
                return StopBatch(items.Count, i, results, watch.ElapsedMilliseconds, "modal_opened",
                    $"A modal dialog blocked the window before step {i} ({elementId}). Remaining {items.Count - i} step(s) were not executed.");
            }

            try
            {
                var (element, _) = ResolveVerified(root, reference, sessionCache);
                if (watch.ElapsedMilliseconds >= budgetMs)
                {
                    return StopBatch(items.Count, i, results, watch.ElapsedMilliseconds, "budget_exhausted",
                        $"Batch time budget ({budgetMs} ms) exhausted after resolving step {i} ({elementId}); no input emitted for step {i}. Inspect before continuing.");
                }
                var state = element.Current;
                if (state.IsPassword) throw new InvalidOperationException("Password controls require the user's direct interaction.");
                if (!state.IsEnabled) throw new InvalidOperationException("The control is disabled.");
                WindowAccess.Verify(target);
                if (reference["actions"] is not JsonArray offered || !offered.Any(v => v?.GetValue<string>() == action))
                    throw new InvalidOperationException($"Action '{action}' was not offered by {elementId}.");

                T Pattern<T>(AutomationPattern id) where T : class => element.TryGetCurrentPattern(id, out var value)
                    ? (T)value : throw Stale();

                var stepResult = new JsonObject { ["elementId"] = elementId, ["action"] = action, ["performed"] = true };
                switch (action)
                {
                    case "set_value":
                        int remainingBudget = Math.Max(150, budgetMs - (int)watch.ElapsedMilliseconds);
                        int settleCap = verify ? Math.Min(SetValueSettleMs, remainingBudget) : 0;
                        var valRes = SetValue(Pattern<ValuePattern>(ValuePattern.Pattern), item.Str("value")!, state.ControlType == ControlType.ComboBox, settleCap, verify);
                        if (valRes.Str("value") is { } reformatted) stepResult["value"] = reformatted;
                        if (valRes.Str("note") is { } note && note.Contains("could not be read back", StringComparison.Ordinal))
                        {
                            stepResult["readbackUnavailable"] = true;
                            results.Add(stepResult);
                            return StopBatch(items.Count, i + 1, results, watch.ElapsedMilliseconds, "readback_unavailable",
                                $"Step {i} ({elementId}) sent set_value, but readback failed (control disappeared or became unreadable). Stopped before executing remaining {items.Count - (i + 1)} step(s); inspect before continuing.");
                        }
                        break;
                    case "toggle":
                        Pattern<TogglePattern>(TogglePattern.Pattern).Toggle();
                        break;
                    case "select":
                        Pattern<SelectionItemPattern>(SelectionItemPattern.Pattern).Select();
                        break;
                    case "invoke":
                        Pattern<InvokePattern>(InvokePattern.Pattern).Invoke();
                        break;
                    case "set_range":
                        Pattern<RangeValuePattern>(RangeValuePattern.Pattern).SetValue(item["number"]!.GetValue<double>());
                        break;
                    default:
                        throw new ArgumentException($"Unsupported batch action '{action}'.");
                }
                results.Add(stepResult);

                if (stopOnModal && i + 1 < items.Count && WindowAccess.HasOwnedModalDialog(rootHandle))
                {
                    return StopBatch(items.Count, i + 1, results, watch.ElapsedMilliseconds, "modal_opened",
                        $"Step {i} ({elementId}) opened a modal dialog. Remaining {items.Count - (i + 1)} step(s) were not executed.");
                }
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
            {
                return StopBatch(items.Count, i, results, watch.ElapsedMilliseconds, "step_failed",
                    $"Stopped at step {i} ({elementId}, {action}): {ex.Message}");
            }
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["completed"] = results.Count,
            ["total"] = items.Count,
            ["remaining"] = 0,
            ["results"] = results,
            ["elapsedMs"] = watch.ElapsedMilliseconds,
            ["note"] = $"Completed {results.Count}/{items.Count} batch action(s). Observation consumed; inspect again if needed."
        };
    }

    private static JsonObject StopBatch(int total, int completed, JsonArray results, long elapsedMs, string reason, string note) => new()
    {
        ["ok"] = false,
        ["completed"] = completed,
        ["total"] = total,
        ["stoppedAt"] = completed,
        ["remaining"] = total - completed,
        ["reason"] = reason,
        ["results"] = results,
        ["elapsedMs"] = elapsedMs,
        ["note"] = note
    };

    private static bool Matches(AutomationElement probe, AutomationElement.AutomationElementInformation cached,
        string? wantedAutomationId, string? wantedRole, string? nameContains, string? textContains)
    {
        if (wantedAutomationId is not null && !string.Equals(cached.AutomationId ?? "", wantedAutomationId, StringComparison.Ordinal))
            return false;
        if (wantedRole is not null && !string.Equals(Role(cached.ControlType), wantedRole, StringComparison.OrdinalIgnoreCase))
            return false;
        if (nameContains is not null && !(cached.Name ?? "").Contains(nameContains, StringComparison.OrdinalIgnoreCase))
            return false;
        if (textContains is not null)
        {
            bool hit = (cached.Name ?? "").Contains(textContains, StringComparison.OrdinalIgnoreCase);
            if (!hit && !cached.IsPassword && GetCachedBool(probe, AutomationElement.IsValuePatternAvailableProperty))
            {
                string? val = probe.GetCachedPropertyValue(ValuePattern.ValueProperty, true) as string;
                hit = !string.IsNullOrEmpty(val) && val.Contains(textContains, StringComparison.OrdinalIgnoreCase);
            }
            if (!hit) return false;
        }
        return true;
    }

    private static (AutomationElement Element, int[] RuntimeId) ResolveVerified(AutomationElement root, JsonObject reference, Dictionary<int, int>? sessionCache)
    {
        var element = root;
        foreach (int index in reference["path"]!.AsArray().Select(value => value!.GetValue<int>()))
        {
            element = Walker.GetFirstChild(element);
            for (int i = 0; i < index && element is not null; i++) element = Walker.GetNextSibling(element);
            if (element is null) throw Stale();
        }
        int[] runtimeId = reference["runtimeId"]!.AsArray().Select(value => value!.GetValue<int>()).ToArray();
        if (!(element.GetRuntimeId() ?? Array.Empty<int>()).SequenceEqual(runtimeId)) throw Stale();
        var state = element.Current;
        VerifyElementSession(state.ProcessId, sessionCache);
        if (state.ProcessId != reference.Int("processId") || Clip(state.Name, 500) != reference.Str("name")
            || Role(state.ControlType) != reference.Str("role")
            || Clip(state.AutomationId, 256) != reference.Str("automationId")) throw Stale();
        return (element, runtimeId);
    }

    // Null when the control can't say yet; it is then read again, and its failure reported, when it is described.
    private static int[]? RuntimeId(AutomationElement element)
    {
        try { return element.GetRuntimeId(); }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }
    private static string Key(int[] id) => string.Join(".", id);

    private static bool GetCachedBool(AutomationElement cachedElement, AutomationProperty property) =>
        cachedElement.GetCachedPropertyValue(property, true) is bool b && b;

    private static JsonObject Describe(AutomationElement element, int[] runtimeId, int[] path, string? parent, ref int textBudget, Dictionary<int, int>? sessionCache = null)
    {
        var updated = element.GetUpdatedCache(DescribeCache);
        var data = updated.Cached;
        VerifyElementSession(data.ProcessId, sessionCache);
        bool password = data.IsPassword;
        var actions = new List<string>();
        if (!password)
            foreach (var pattern in Patterns)
                if (GetCachedBool(updated, pattern.Available)) actions.AddRange(pattern.Actions);
        if (data.IsKeyboardFocusable && !password) actions.Add("focus");
        var bounds = data.BoundingRectangle;
        var node = new JsonObject
        {
            ["parent"] = parent, ["depth"] = path.Length,
            ["role"] = Role(data.ControlType),
            ["name"] = Clip(data.Name, 500), ["automationId"] = Clip(data.AutomationId, 256),
            ["className"] = Clip(data.ClassName, 128), ["enabled"] = data.IsEnabled,
            ["offscreen"] = data.IsOffscreen, ["focused"] = data.HasKeyboardFocus, ["password"] = password,
            ["bounds"] = bounds.IsEmpty ? null : WindowAccess.RectangleJson(new Rectangle(
                (int)bounds.X, (int)bounds.Y, Math.Max(0, (int)bounds.Width), Math.Max(0, (int)bounds.Height))),
            ["actions"] = new JsonArray(actions.Select(value => (JsonNode)value).ToArray()),
            // Private references are retained by the host and removed from public results.
            ["path"] = new JsonArray(path.Select(value => (JsonNode)value).ToArray()),
            ["runtimeId"] = new JsonArray(runtimeId.Select(value => (JsonNode)value).ToArray()),
            ["processId"] = data.ProcessId
        };
        if (!password)
        {
            string? text = null;
            if (GetCachedBool(updated, AutomationElement.IsValuePatternAvailableProperty))
            {
                bool readOnly = updated.GetCachedPropertyValue(ValuePattern.IsReadOnlyProperty, true) is bool ro
                    ? ro
                    : (updated.TryGetCachedPattern(ValuePattern.Pattern, out var vp) ? ((ValuePattern)vp).Cached.IsReadOnly : false);
                node["readOnly"] = readOnly;
                if (textBudget > 0)
                {
                    text = updated.GetCachedPropertyValue(ValuePattern.ValueProperty, true) as string;
                    if (text is null && updated.TryGetCachedPattern(ValuePattern.Pattern, out var vp2))
                        text = ((ValuePattern)vp2).Cached.Value;
                }
                if (readOnly) actions.Remove("set_value");
            }
            else if (textBudget > 0 && GetCachedBool(updated, AutomationElement.IsTextPatternAvailableProperty)
                && element.TryGetCurrentPattern(TextPattern.Pattern, out var document))
            {
                var pattern = (TextPattern)document;
                // The client hands back null for a range or a selection the app didn't provide.
                text = pattern.DocumentRange?.GetText(Math.Min(textBudget, 3000));
                var selected = pattern.GetSelection()?.FirstOrDefault()?.GetText(Math.Min(textBudget, 1000));
                if (!string.IsNullOrEmpty(selected))
                {
                    node["selectedText"] = Clip(selected, textBudget);
                    textBudget -= node.Str("selectedText")!.Length;
                }
            }
            if (!string.IsNullOrEmpty(text))
            {
                string limited = Clip(text, Math.Min(textBudget, 3000));
                node["text"] = limited;
                textBudget -= limited.Length;
            }
        }
        if (!password && GetCachedBool(updated, AutomationElement.IsTogglePatternAvailableProperty)
            && updated.GetCachedPropertyValue(TogglePattern.ToggleStateProperty, true) is ToggleState toggleState)
            node["toggleState"] = toggleState.ToString();
        if (!password && GetCachedBool(updated, AutomationElement.IsSelectionItemPatternAvailableProperty)
            && updated.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, true) is bool isSelected)
            node["selected"] = isSelected;
        if (!password && GetCachedBool(updated, AutomationElement.IsExpandCollapsePatternAvailableProperty)
            && updated.GetCachedPropertyValue(ExpandCollapsePattern.ExpandCollapseStateProperty, true) is ExpandCollapseState expandState)
            node["expandState"] = expandState.ToString();
        if (!password && GetCachedBool(updated, AutomationElement.IsRangeValuePatternAvailableProperty)
            && updated.TryGetCachedPattern(RangeValuePattern.Pattern, out var rangeObj))
        {
            var state = ((RangeValuePattern)rangeObj).Cached;
            node["range"] = new JsonObject
            {
                ["value"] = Finite(state.Value), ["minimum"] = Finite(state.Minimum), ["maximum"] = Finite(state.Maximum),
                ["smallChange"] = Finite(state.SmallChange), ["largeChange"] = Finite(state.LargeChange), ["readOnly"] = state.IsReadOnly
            };
            if (state.IsReadOnly) actions.Remove("set_range");
        }
        if (!password && GetCachedBool(updated, AutomationElement.IsScrollPatternAvailableProperty)
            && updated.TryGetCachedPattern(ScrollPattern.Pattern, out var scrollObj))
        {
            var state = ((ScrollPattern)scrollObj).Cached;
            node["scroll"] = new JsonObject
            {
                ["horizontal"] = state.HorizontallyScrollable, ["vertical"] = state.VerticallyScrollable,
                ["horizontalPercent"] = Finite(state.HorizontalScrollPercent), ["verticalPercent"] = Finite(state.VerticalScrollPercent)
            };
        }
        node["actions"] = new JsonArray(actions.Select(value => (JsonNode)value).ToArray());
        return node;
    }

    public static JsonObject Act(WindowTarget target, JsonObject reference, JsonObject request)
    {
        var root = AutomationElement.FromHandle(WindowAccess.Verify(target));
        var (element, _) = ResolveVerified(root, reference, null);
        var state = element.Current;
        if (state.IsPassword) throw new InvalidOperationException("Password controls require the user's direct interaction.");
        if (!state.IsEnabled) throw new InvalidOperationException("The control is disabled. Inspect again.");
        WindowAccess.Verify(target);
        string action = request.Str("action") ?? throw new ArgumentException("An element action is required.");
        if (reference["actions"] is not JsonArray actions || !actions.Any(value => value?.GetValue<string>() == action))
            throw new InvalidOperationException("That action was not offered by the observed control. Inspect again.");
        T Pattern<T>(AutomationPattern id) where T : class => element.TryGetCurrentPattern(id, out var value)
            ? (T)value : throw Stale();
        switch (action)
        {
            case "invoke": Pattern<InvokePattern>(InvokePattern.Pattern).Invoke(); break;
            case "focus": element.SetFocus(); break;
            case "set_value": return SetValue(Pattern<ValuePattern>(ValuePattern.Pattern), request.Str("value")!, state.ControlType == ControlType.ComboBox);
            case "toggle": Pattern<TogglePattern>(TogglePattern.Pattern).Toggle(); break;
            case "select": Pattern<SelectionItemPattern>(SelectionItemPattern.Pattern).Select(); break;
            case "expand": Pattern<ExpandCollapsePattern>(ExpandCollapsePattern.Pattern).Expand(); break;
            case "collapse": Pattern<ExpandCollapsePattern>(ExpandCollapsePattern.Pattern).Collapse(); break;
            case "scroll_into_view": Pattern<ScrollItemPattern>(ScrollItemPattern.Pattern).ScrollIntoView(); break;
            case "scroll":
                var amount = request.Str("amount") == "large" ? ScrollAmount.LargeIncrement : ScrollAmount.SmallIncrement;
                if (request.Str("direction") is "up" or "left") amount = request.Str("amount") == "large" ? ScrollAmount.LargeDecrement : ScrollAmount.SmallDecrement;
                Pattern<ScrollPattern>(ScrollPattern.Pattern).Scroll(
                    request.Str("direction") is "left" or "right" ? amount : ScrollAmount.NoAmount,
                    request.Str("direction") is "up" or "down" ? amount : ScrollAmount.NoAmount);
                break;
            case "set_range": Pattern<RangeValuePattern>(RangeValuePattern.Pattern).SetValue(request["number"]!.GetValue<double>()); break;
            default: throw new ArgumentException("Unknown element action.");
        }
        return Performed(action);
    }

    private static JsonObject Performed(string action) =>
        new() { ["performed"] = action, ["note"] = "Observation consumed. Inspect again before the next action." };

    /// <summary>How long set_value watches for the control to take its new value. Chrome shows a change a moment later.</summary>
    internal const int SetValueSettleMs = 1500;

    /// <summary>
    /// Sets a value and reads it back. Some controls accept the call and ignore it, as Chrome's drop-down lists
    /// (&lt;select&gt;) do, and "performed" would then let an agent submit a form with the old choice. The failure never
    /// quotes the control's text: the pipe server logs errors, and a field can hold anything.
    /// </summary>
    private static JsonObject SetValue(ValuePattern pattern, string value, bool list, int settleMs = SetValueSettleMs, bool verify = true)
    {
        string before = pattern.Current.Value ?? "";
        pattern.SetValue(value);
        if (!verify) return Performed("set_value");
        string now;
        var watch = Stopwatch.StartNew();
        try
        {
            now = pattern.Current.Value ?? "";
            while (now == before && now != value && watch.ElapsedMilliseconds < settleMs)
            {
                Thread.Sleep(50);
                now = pattern.Current.Value ?? "";
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or TimeoutException
            or System.Runtime.InteropServices.COMException)
        {
            // The value was already sent, so this must not read as "nothing happened".
            var unread = Performed("set_value");
            unread["readback"] = "unavailable";
            unread["note"] = "The value was sent, but the control could not be read back (it may have gone away). Inspect again before the next action.";
            return unread;
        }
        if (now == value) { var exact = Performed("set_value"); exact["readback"] = "exact"; return exact; }
        if (now != before)
        {
            // An app may reformat what it was given, for example a number field that adds its separators.
            var changed = Performed("set_value");
            changed["readback"] = "changed";
            changed["value"] = Clip(now, 500);
            changed["note"] = "The control changed the value it was given. Observation consumed. Inspect again before the next action.";
            return changed;
        }
        throw new InvalidOperationException(
            $"The control accepted set_value but still showed its old value {settleMs} ms later. It ignored the change, or "
            + "took it and kept its old text (a tag field that adds a tag, a value it rewrites, a change still pending). "
            + (list ? "Drop-down lists such as Chrome's ignore set_value: expand the list and select the option, or click it. " : "")
            + "Inspect again before you retry.");
    }

    /// <summary>The role of a control whose type .NET's UI Automation client can't name.</summary>
    internal const string UnknownRole = "Unknown";

    /// <summary>
    /// The control type's programmatic name without its prefix, such as Button. .NET's client names only the types up to
    /// Separator and returns no type at all for later ones, SemanticZoom and AppBar, which File Explorer's command bar is.
    /// </summary>
    internal static string Role(ControlType? type) => type?.ProgrammaticName.Replace("ControlType.", "") ?? UnknownRole;

    private static InvalidOperationException Stale() => new("The control changed since observation. Inspect again; the action was not replayed.");
    private static void VerifyElementSession(int pid, Dictionary<int, int>? cache = null)
    {
        int current = (int)Core.Session.ChildSession.CurrentSessionId();
        if (cache is not null && cache.TryGetValue(pid, out int cachedSession))
        {
            if (cachedSession != current)
                throw new InvalidOperationException("Refusing an accessibility element outside the seat session.");
            return;
        }
        // A vanished process has no session; refuse it like any element outside the seat.
        int session = Core.Native.ProcessFacts.SessionId((uint)pid) ?? -1;
        if (cache is not null) cache[pid] = session;
        if (session != current)
            throw new InvalidOperationException("Refusing an accessibility element outside the seat session.");
    }
    private static string Clip(string? value, int maximum) => string.IsNullOrEmpty(value) || maximum <= 0 ? "" : value[..Math.Min(value.Length, maximum)];
    private static JsonNode? Finite(double value) => double.IsFinite(value) ? JsonValue.Create(value) : null;
}
