using System.Text.Json.Nodes;
using System.Text.Json;
using Anode.Core.Bridge;

namespace Anode.Mcp;

internal static partial class Tools
{
    internal static string? ValidateArguments(string name, JsonObject arguments)
    {
        var tool = All.First(t => t.Name == name);
        if (ValidateValue(arguments, tool.Schema, "arguments") is { } error) return error;
        if (name == "seat_key") return Core.Input.KeyCodes.ChordProblem(arguments.Str("keys")!);
        bool Has(string field) => arguments.ContainsKey(field);
        if (name == "seat_lease")
        {
            string action = arguments.Str("action") ?? "status";
            if (Has("ttlSeconds") && action is not "acquire" and not "renew") return "arguments.ttlSeconds is only allowed for acquire/renew.";
            if (Has("waitSeconds") && action != "acquire") return "arguments.waitSeconds is only allowed for acquire.";
            if (Has("cancelJobs") && action != "release") return "arguments.cancelJobs is only allowed for release.";
        }
        if (name == "seat_exec")
        {
            if (string.IsNullOrWhiteSpace(arguments["path"]!.GetValue<string>()) || arguments.Str("path")!.Contains('\0')) return "path must name an executable without null characters.";
            if (arguments["cwd"] is { } cwd && (!Path.IsPathFullyQualified(cwd.GetValue<string>()) || !Directory.Exists(cwd.GetValue<string>()))) return "cwd must be an existing absolute directory.";
            if (arguments["args"] is JsonArray argv && (argv.Count > 256 || argv.Any(a => a!.GetValue<string>().Contains('\0'))
                || argv.Sum(a => Core.Launch.DaemonLauncher.Quote(a!.GetValue<string>()).Length + 1) + arguments.Str("path")!.Length > 30000)) return "args contain null characters or exceed the Windows command-line limit.";
            if (arguments["env"] is JsonObject variables && (variables.Count > 64 || variables.Any(v => string.IsNullOrWhiteSpace(v.Key) || v.Key.Contains('=') || v.Key.Contains('\0') || v.Value!.GetValue<string>().Contains('\0') || v.Value.GetValue<string>().Length > 16000))) return "env requires at most 64 valid variable names and bounded string values.";
            if (arguments.ToJsonString().Length > 262144) return "Execution request exceeds its size limit.";
        }
        if (name == "seat_job")
        {
            if (arguments.Str("action") == "list")
            {
                if (arguments.Count != 1) return "list takes no jobId, cursor or wait arguments.";
                return null;
            }
            if (arguments.Str("jobId") is not { Length: > 0 and <= 128 }) return "jobId must be a returned job identifier.";
            if (arguments.Str("after") is { } after && !long.TryParse(after, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)) return "after must be a returned output cursor.";
        }
        if (name == "seat_wait")
        {
            if (!new[] { "automationId", "name", "role", "textContains" }.Any(Has)) return "Provide at least one control selector.";
            foreach (string selector in new[] { "automationId", "name", "role", "textContains" })
                if (arguments.Str(selector) is { } value && value.Length is 0 or > 1000) return $"arguments.{selector} must have 1-1000 characters.";
            if (arguments.Str("state") == "missing" && Has("textContains")) return "arguments.state missing requires a stable control selector without arguments.textContains; bounded text cannot prove absence.";
        }
        if (name is "seat_click" or "seat_move")
        {
            if (Has("x") != Has("y")) return "Provide both x and y.";
            if (name == "seat_move" && (Has("dx") != Has("dy") || Has("x") == Has("dx")))
                return "Provide either x and y or dx and dy.";
            if (name == "seat_click" && arguments.Str("frameId") is { } frameId && frameId.Length is 0 or > 64)
                return "arguments.frameId must contain 1-64 characters.";
        }
        if (name == "seat_screenshot")
        {
            int regionCount = new[] { "x", "y", "width", "height" }.Count(Has);
            if (regionCount is > 0 and < 4) return "Cropping seat_screenshot requires x, y, width and height together.";
        }
        if (name == "seat_find")
        {
            if (!new[] { "automationId", "nameContains", "role", "textContains" }.Any(Has))
                return "Provide at least one search filter (automationId, nameContains, role, or textContains).";
            foreach (string filter in new[] { "automationId", "nameContains", "role", "textContains" })
                if (arguments.Str(filter) is { } value && value.Length is 0 or > 1000)
                    return $"arguments.{filter} must have 1-1000 characters.";
        }
        if (name == "seat_read")
        {
            if (arguments["elementIds"] is not JsonArray ids || ids.Count is 0 or > 20
                || ids.Any(item => item!.GetValue<string>().Length is 0 or > 256))
                return "elementIds requires 1-20 non-empty control IDs.";
        }
        if (name == "seat_fill")
        {
            if (arguments["fields"] is not JsonArray fields || fields.Count is 0 or > 20)
                return "fields requires 1-20 control action items.";
            for (int i = 0; i < fields.Count; i++)
            {
                var field = fields[i]!.AsObject();
                string eid = field.Str("elementId") ?? "";
                if (eid.Length is 0 or > 256) return $"fields[{i}].elementId must contain 1-256 characters.";
                string action = field.Str("action") ?? "set_value";
                bool hasVal = field.ContainsKey("value"), hasNum = field.ContainsKey("number");
                if (hasVal != (action == "set_value")) return $"fields[{i}]: only set_value requires value.";
                if (hasNum != (action == "set_range")) return $"fields[{i}]: only set_range requires number.";
                if (hasVal && field["value"]!.GetValue<string>().Length > 16000)
                    return $"fields[{i}].value is limited to 16000 characters.";
            }
        }
        if (name == "seat_kill_process" && Has("pid") == Has("name")) return "Provide exactly one of pid or name.";
        if (name == "seat_act" && ValidateAct(arguments) is { } actProblem) return actProblem;
        if (name == "seat_type" && Core.Input.TextTyping.Problem(arguments.Str("text")!, arguments.Int("perCharMs")) is { } typing) return typing;
        if (name == "seat_sequence")
        {
            if (arguments.Str("frameId") is { } frameId && frameId.Length is 0 or > 64)
                return "arguments.frameId must contain 1-64 characters.";
            if (arguments["steps"] is not JsonArray steps || steps.Count is 0 or > 15)
                return "arguments.steps requires 1-15 action items.";
            int effectiveBudget = arguments.Int("budgetMs") ?? 15_000;
            long estimatedMinMs = 0;
            for (int i = 0; i < steps.Count; i++)
            {
                var step = steps[i]!.AsObject();
                string action = step.Str("action")!;
                bool HasStep(string k) => step.ContainsKey(k);
                string[] allowed = action switch
                {
                    "click" => new[] { "action", "x", "y", "button", "count", "holdMs", "afterMs" },
                    "move" => new[] { "action", "x", "y", "afterMs" },
                    "type" => new[] { "action", "text", "perCharMs", "afterMs" },
                    "key" => new[] { "action", "keys", "holdMs", "afterMs" },
                    "scroll" => new[] { "action", "amount", "horizontal", "afterMs" },
                    "wait" => new[] { "action", "ms", "afterMs" },
                    _ => Array.Empty<string>()
                };
                foreach (var kv in step)
                    if (!allowed.Contains(kv.Key))
                        return $"arguments.steps[{i}]: '{kv.Key}' is not allowed for action '{action}'.";
                if (action == "click")
                {
                    if (HasStep("x") != HasStep("y")) return $"arguments.steps[{i}]: Provide both x and y.";
                    if (step.Int("holdMs") is int hm && hm < 1) return $"arguments.steps[{i}].holdMs must be at least 1 for click.";
                    int clicks = step.Int("count") ?? 1;
                    int hold = step.Int("holdMs") ?? 20;
                    estimatedMinMs += clicks * hold + (clicks > 1 ? (clicks - 1) * 40 : 0);
                }
                else if (action == "move")
                {
                    if (!HasStep("x") || !HasStep("y")) return $"arguments.steps[{i}]: move requires x and y.";
                }
                else if (action == "type")
                {
                    string? text = step.Str("text");
                    if (text is not { Length: > 0 and <= 500 }) return $"arguments.steps[{i}].text requires 1-500 characters.";
                    long remainingForStep = Math.Max(0, effectiveBudget - estimatedMinMs);
                    int planAllowance = (int)Math.Min(Core.Input.TextTyping.BudgetMs, remainingForStep * 3L / 4);
                    if (Core.Input.TextTyping.Problem(text, step.Int("perCharMs"), planAllowance) is { } problem)
                        return $"arguments.steps[{i}]: {problem}";
                    estimatedMinMs += Core.Input.TextTyping.MinimumMs(Core.Input.TextTyping.Units(text), step.Int("perCharMs") ?? Core.Input.TextTyping.DefaultPerCharMs);
                }
                else if (action == "key")
                {
                    string? keys = step.Str("keys");
                    if (string.IsNullOrWhiteSpace(keys)) return $"arguments.steps[{i}].keys is required for key.";
                    if (Core.Input.KeyCodes.ChordProblem(keys) is { } problem) return $"arguments.steps[{i}]: {problem}";
                    estimatedMinMs += Math.Max(1, step.Int("holdMs") ?? 40);
                }
                else if (action == "scroll")
                {
                    if (step.Int("amount") is int amt && amt == 0) return $"arguments.steps[{i}].amount must be non-zero.";
                }
                else if (action == "wait")
                {
                    if (!HasStep("ms")) return $"arguments.steps[{i}].ms is required for wait.";
                    estimatedMinMs += step.Int("ms")!.Value;
                }
                if (i + 1 < steps.Count)
                    estimatedMinMs += step.Int("afterMs") ?? (action == "wait" ? 0 : 40);
                if (estimatedMinMs > effectiveBudget)
                    return $"arguments.steps exceeds budgetMs ({effectiveBudget} ms) by step {i}; reduce waits/typing or increase budgetMs.";
            }
        }
        if (name == "seat_display")
        {
            bool reset = arguments.Bool("reset") == true;
            if (Has("width") != Has("height")) return "Provide both width and height.";
            if (reset && (Has("width") || Has("scale"))) return "reset restores the startup display; it takes no width, height or scale.";
            if (!reset && !Has("width") && !Has("scale")) return "Provide width and height, scale, or reset=true. seat_status reports the current display.";
            if (arguments.Int("width") is int width && width % 2 != 0) return $"The width must be even, such as 1366 or 1920; Remote Desktop cannot show a display {width} pixels wide.";
            if (Has("maxWidth") && arguments.Bool("screenshot") != true) return "arguments.maxWidth applies only with screenshot=true.";
        }
        if (name.StartsWith("seat_", StringComparison.Ordinal))
            foreach (string key in new[] { "windowId", "snapshotId", "elementId", "query" })
                if (arguments[key] is { } text && (text.GetValue<string>().Length is 0 or > 256)) return $"{key} must contain 1-256 characters.";
        if (name == "seat_window")
        {
            string action = arguments["action"]!.GetValue<string>();
            foreach (string key in new[] { "x", "y", "width", "height" })
                if (Has(key) != (action == "move")) return "Move requires x, y, width and height; other window actions take no geometry.";
        }
        if (name == "seat_element")
        {
            string action = arguments["action"]!.GetValue<string>();
            if (Has("value") != (action == "set_value")) return "Only set_value requires value.";
            if (Has("number") != (action == "set_range")) return "Only set_range requires number.";
            if (Has("direction") != (action == "scroll") || Has("amount") && action != "scroll") return "Only scroll takes direction and amount; direction is required.";
            if (arguments["value"]?.GetValue<string>().Length > 16000) return "value is limited to 16000 characters.";
        }
        return null;
    }

    internal static string? ValidateOperation(string op, JsonObject arguments)
    {
        var tool = All.FirstOrDefault(t => t.Op == op);
        return tool is null ? null : ValidateArguments(tool.Name, arguments);
    }

    private static string? ValidateValue(JsonNode? value, JsonObject schema, string path)
    {
        string type = schema["type"]!.GetValue<string>();
        bool matches = type switch
        {
            "object" => value is JsonObject,
            "array" => value is JsonArray,
            "string" => value?.GetValueKind() == JsonValueKind.String,
            "boolean" => value?.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
            "integer" => value is JsonValue integer && integer.TryGetValue<int>(out _),
            "number" => value is JsonValue number && number.TryGetValue<double>(out double n) && double.IsFinite(n),
            _ => false
        };
        if (!matches) return $"{path} must be {type}.";
        if (schema["enum"] is JsonArray allowed && !allowed.Any(option => JsonNode.DeepEquals(option, value)))
            return $"{path} must be {Choices(allowed.Select(option => option!.ToString()).ToArray())}.";
        if (type == "integer" && value is JsonValue integerValue)
        {
            int number = integerValue.GetValue<int>();
            if (schema["minimum"] is { } min && number < min.GetValue<int>()) return $"{path} must be at least {min}.";
            if (schema["maximum"] is { } max && number > max.GetValue<int>()) return $"{path} must be at most {max}.";
        }
        if (value is JsonObject obj)
        {
            if (schema["required"] is JsonArray required)
                foreach (var field in required)
                    if (!obj.ContainsKey(field!.GetValue<string>())) return $"{path}.{field} is required.";
            var properties = schema["properties"] as JsonObject;
            foreach (var (key, child) in obj)
            {
                var childSchema = properties?[key] as JsonObject ?? schema["additionalProperties"] as JsonObject;
                if (childSchema is not null)
                {
                    if (ValidateValue(child, childSchema, $"{path}.{key}") is { } error) return error;
                }
                else if (schema["additionalProperties"]?.ToString() == "false") return $"Unknown argument '{path}.{key}'.";
            }
        }
        if (value is JsonArray array && schema["items"] is JsonObject itemSchema)
            for (int i = 0; i < array.Count; i++)
                if (ValidateValue(array[i], itemSchema, $"{path}[{i}]") is { } error) return error;
        return null;
    }

    private static string Choices(string[] values) =>
        values.Length == 1 ? values[0] : string.Join(", ", values[..^1]) + " or " + values[^1];
}
