using System.Text.Json.Nodes;
using Anode.Core.Bridge;

namespace Anode.Mcp;

internal static partial class Tools
{
    private static readonly Dictionary<string, string[]> ActStepFields = new()
    {
        ["invoke"] = new[] { "window", "control" }, ["select"] = new[] { "window", "control" },
        ["expand"] = new[] { "window", "control" }, ["collapse"] = new[] { "window", "control" }, ["focus"] = new[] { "window", "control" },
        ["set_value"] = new[] { "window", "control", "value", "allowReformat" },
        ["set_toggle"] = new[] { "window", "control", "on" },
        ["click"] = new[] { "x", "y", "window", "control", "button", "count", "holdMs" },
        ["type"] = new[] { "text", "perCharMs", "window", "control" },
        ["key"] = new[] { "keys", "holdMs", "window", "control" },
        ["scroll"] = new[] { "amount", "horizontal" },
        ["wait_window"] = new[] { "window", "state", "timeoutMs", "bind" },
        ["wait_control"] = new[] { "window", "control", "state", "expect", "read", "timeoutMs" },
        ["wait_pixels"] = new[] { "mode", "region", "quietMs", "timeoutMs" },
        ["wait_ms"] = new[] { "ms" }
    };

    private static string? WindowSelectorProblem(JsonObject? selector, string path)
    {
        if (selector is null) return $"{path} is required.";
        foreach (string key in new[] { "windowId", "process", "titleContains" })
            if (selector.Str(key) is { } text && text.Length is 0 or > 256) return $"{path}.{key} must contain 1-256 characters.";
        bool any = selector.Str("windowId") is not null || selector.Str("process") is not null
            || selector.Str("titleContains") is not null || selector.Bool("foreground") == true;
        return any ? null : $"{path} needs windowId, process, titleContains or foreground=true.";
    }

    private static string? ControlSelectorProblem(JsonObject? selector, string path)
    {
        if (selector is null) return $"{path} is required.";
        bool any = false;
        foreach (string key in new[] { "automationId", "name", "nameContains", "role", "textContains" })
        {
            if (selector.Str(key) is not { } text) continue;
            if (text.Length is 0 or > 1000) return $"{path}.{key} must contain 1-1000 characters.";
            any = true;
        }
        return any ? null : $"{path} needs at least one of automationId, name, nameContains, role or textContains.";
    }

    /// <summary>
    /// Everything about a seat_act plan that can be checked before any step runs, including the plan's least possible
    /// duration against its budget. Waits count by their own minimum (zero), not their timeout, which is a limit.
    /// </summary>
    internal static string? ValidateAct(JsonObject arguments)
    {
        if (arguments["steps"] is not JsonArray steps || steps.Count is 0 or > 20) return "arguments.steps requires 1-20 steps.";
        int budget = arguments.Int("budgetMs") ?? 20_000;
        long minimumMs = 0;
        for (int i = 0; i < steps.Count; i++)
        {
            string path = $"arguments.steps[{i}]";
            var step = steps[i]!.AsObject();
            string action = step.Str("action")!;
            var allowed = ActStepFields[action];
            foreach (var (key, _) in step)
                if (key != "action" && !allowed.Contains(key)) return $"{path}: '{key}' is not allowed for {action}.";
            bool Has(string key) => step.ContainsKey(key);

            switch (action)
            {
                case "invoke": case "select": case "expand": case "collapse": case "focus": case "set_value": case "set_toggle":
                    if (WindowSelectorProblem(step.Obj("window"), path + ".window") is { } w) return w;
                    if (ControlSelectorProblem(step.Obj("control"), path + ".control") is { } c) return c;
                    if (action == "set_value" && (step.Str("value") is not { } value || value.Length > 16_000))
                        return $"{path}.value is required, up to 16000 characters.";
                    if (action == "set_toggle" && step.Bool("on") is null) return $"{path}.on (true or false) is required.";
                    break;
                case "click":
                {
                    bool coordinates = Has("x") || Has("y"), target = Has("window") || Has("control");
                    if (coordinates == target) return $"{path}: give either x and y, or window and control.";
                    if (coordinates && !(Has("x") && Has("y"))) return $"{path}: give both x and y.";
                    if (target)
                    {
                        if (WindowSelectorProblem(step.Obj("window"), path + ".window") is { } clickWindow) return clickWindow;
                        if (ControlSelectorProblem(step.Obj("control"), path + ".control") is { } clickControl) return clickControl;
                    }
                    int clicks = step.Int("count") ?? 1;
                    minimumMs += clicks * (step.Int("holdMs") ?? 20) + (clicks - 1) * 40;
                    break;
                }
                case "type":
                case "key":
                {
                    if (Has("window") != Has("control")) return $"{path}: window and control go together to prove keyboard focus.";
                    if (Has("control"))
                    {
                        if (WindowSelectorProblem(step.Obj("window"), path + ".window") is { } focusWindow) return focusWindow;
                        if (ControlSelectorProblem(step.Obj("control"), path + ".control") is { } focusControl) return focusControl;
                    }
                    if (action == "type")
                    {
                        if (step.Str("text") is not { Length: > 0 and <= 500 } text) return $"{path}.text requires 1-500 characters.";
                        // Tab and Enter move focus or submit, so text bound to one control cannot contain them; use a key step.
                        if (Has("control") && text.IndexOfAny(new[] { '\t', '\n', '\r' }) >= 0)
                            return $"{path}.text bound to a control cannot contain Tab or line breaks; send them with a key step.";
                        // Typing plans for three quarters of the time it is given, as TextTyping.Type does.
                        long allowance = Math.Min(Core.Input.TextTyping.BudgetMs, Math.Max(0, budget - minimumMs) * 3L / 4);
                        if (Core.Input.TextTyping.Problem(text, step.Int("perCharMs"), (int)allowance) is { } typing) return $"{path}: {typing}";
                        minimumMs += Core.Input.TextTyping.MinimumMs(Core.Input.TextTyping.Units(text), step.Int("perCharMs") ?? Core.Input.TextTyping.DefaultPerCharMs);
                    }
                    else
                    {
                        if (step.Str("keys") is not { Length: > 0 } keys) return $"{path}.keys is required.";
                        if (Core.Input.KeyCodes.ChordProblem(keys) is { } chord) return $"{path}: {chord}";
                        minimumMs += step.Int("holdMs") ?? 40;
                    }
                    break;
                }
                case "scroll":
                    if (step.Int("amount") is 0) return $"{path}.amount must be non-zero.";
                    break;
                case "wait_window":
                    if (WindowSelectorProblem(step.Obj("window"), path + ".window") is { } ww) return ww;
                    if (step.Obj("window")!.Bool("foreground") == true) return $"{path}.window: use state=foreground instead of foreground=true.";
                    if (step.Str("state") is not ("appear" or "disappear" or "foreground")) return $"{path}.state must be appear, disappear or foreground.";
                    break;
                case "wait_control":
                {
                    if (WindowSelectorProblem(step.Obj("window"), path + ".window") is { } wc) return wc;
                    if (ControlSelectorProblem(step.Obj("control"), path + ".control") is { } cc) return cc;
                    string wcState = step.Str("state") ?? "";
                    if (wcState is not ("exists" or "missing" or "enabled" or "disabled")) return $"{path}.state must be exists, missing, enabled or disabled.";
                    if (wcState == "missing" && step.Obj("control")!.Str("textContains") is not null)
                        return $"{path}: missing needs a stable selector without textContains; bounded text cannot prove absence.";
                    var expect = step.Obj("expect");
                    var read = step["read"] as JsonArray;
                    if (wcState == "missing" && (expect is not null || read is not null))
                        return $"{path}: expect and read cannot be used with state=missing.";
                    if (expect is not null)
                    {
                        if (expect.Count == 0) return $"{path}.expect requires at least one field.";
                        foreach (string sKey in new[] { "name", "value" })
                            if (expect.Str(sKey) is { Length: > 16_000 }) return $"{path}.expect.{sKey} is limited to 16000 characters.";
                        if (expect.Bool("enabled") is bool expEnabled)
                        {
                            if (wcState == "enabled" && !expEnabled) return $"{path}: state=enabled contradicts expect.enabled=false.";
                            if (wcState == "disabled" && expEnabled) return $"{path}: state=disabled contradicts expect.enabled=true.";
                        }
                    }
                    if (read is not null)
                    {
                        if (read.Count is 0 or > 7) return $"{path}.read requires 1-7 field names.";
                        var seenFields = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var item in read)
                        {
                            string field = item!.GetValue<string>();
                            if (!seenFields.Add(field)) return $"{path}.read contains duplicate field '{field}'.";
                        }
                    }
                    break;
                }
                case "wait_pixels":
                {
                    // A settling wait lasts at least its quiet period.
                    int quiet = step.Int("quietMs") ?? 200, timeout = step.Int("timeoutMs") ?? 5_000;
                    if ((step.Str("mode") ?? "change_then_stable") != "change")
                    {
                        if (quiet > timeout) return $"{path}.quietMs ({quiet}) cannot exceed timeoutMs ({timeout}).";
                        minimumMs += quiet;
                    }
                    break;
                }
                case "wait_ms":
                    if (step.Int("ms") is not int ms) return $"{path}.ms is required.";
                    minimumMs += ms;
                    break;
            }
            if (minimumMs > budget)
                return $"arguments.steps: the plan needs at least {minimumMs} ms by step {i}, more than budgetMs ({budget}). Raise budgetMs or shorten waits and typing.";
        }
        if (arguments.Obj("observeAfter") is { } observeAfter && WindowSelectorProblem(observeAfter.Obj("window"), "arguments.observeAfter.window") is { } o)
            return o;
        return null;
    }
}
