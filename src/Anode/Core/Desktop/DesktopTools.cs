using System.Text.Json.Nodes;
using Anode.Core.Bridge;
using Anode.Core.Capture;

namespace Anode.Core.Desktop;

internal sealed class DesktopTools
{
    private readonly DesktopReferences _references = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<JsonObject, CancellationToken, Task<JsonObject>> _worker;
    public DesktopTools(Func<JsonObject, CancellationToken, Task<JsonObject>>? worker = null) => _worker = worker ?? DesktopWorker.CallAsync;
    public void InvalidateObservations() => _references.InvalidateObservations();
    public void InvalidateLease() => _references.Clear();

    /// <summary>One worker request under the desktop gate, for seat_act steps.</summary>
    public async Task<JsonObject> RunWorkerAsync(JsonObject request, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try { return await _worker(request, cancel).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    /// <summary>The private target of a public window ID; throws when unknown or expired.</summary>
    public WindowTarget ResolveWindowId(string windowId) => _references.Window(windowId);

    /// <summary>A public window ID for a verified target, reusing an existing one.</summary>
    public string PublicWindowId(WindowTarget target) => _references.RememberWindow(target);

    public static string? ToolName(string op) => op switch
    {
        "desktop.windows" => "seat_windows", "desktop.observe" => "seat_observe",
        "desktop.find" => "seat_find", "desktop.read" => "seat_read", "desktop.fill" => "seat_fill",
        "desktop.window" => "seat_window", "desktop.element" => "seat_element",
        "desktop.capabilities" => "seat_capabilities", "desktop.wait" => "seat_wait", _ => null
    };

    public async Task<JsonObject> HandleAsync(string op, JsonObject arguments, CancellationToken cancel = default)
    {
        var args = Core.Agents.AgentAccess.Arguments(arguments);
        string tool = ToolName(op) ?? throw new ArgumentException("Unknown desktop operation.");
        if (Mcp.Tools.ValidateArguments(tool, args) is { } error) return JsonLine.Fail(error);
        if (op == "desktop.wait") return await DesktopWait.RunFastAsync(args,
            (windowId, token) => ObserveRawForWaitAsync(windowId, token),
            (windowId, window, raw, registerSnapshot) => FinalizeWaitObservation(windowId, window, raw, registerSnapshot),
            cancel).ConfigureAwait(false);
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            JsonObject result;
            if (op == "desktop.capabilities")
            {
                args["op"] = "capabilities";
                return JsonLine.Ok(await _worker(args, cancel).ConfigureAwait(false));
            }
            if (op == "desktop.windows")
            {
                result = await _worker(new JsonObject { ["op"] = "windows" }, cancel).ConfigureAwait(false);
                var windows = new JsonArray();
                foreach (var window in result["windows"]!.AsArray().OfType<JsonObject>())
                {
                    var target = WindowTarget.FromJson(window.Obj("target")!);
                    if (args.Int("pid") is int pid && target.Pid != pid) continue;
                    if (args.Str("query") is { } query && !(window.Str("title") ?? "").Contains(query, StringComparison.OrdinalIgnoreCase)
                        && !(window.Str("process") ?? "").Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                    var item = (JsonObject)window.DeepClone();
                    item.Remove("target");
                    item["windowId"] = _references.RememberWindow(target);
                    windows.Add(item);
                }
                result["windows"] = windows;
            }
            else if (op == "desktop.element")
            {
                var (window, element) = _references.TakeElement(args.Str("snapshotId")!, args.Str("elementId")!);
                // All observations are invalid after an attempted action, including a timeout.
                _references.InvalidateObservations();
                args["target"] = window.ToJson();
                args["element"] = element;
                args["op"] = "element";
                result = await _worker(args, cancel).ConfigureAwait(false);
            }
            else if (op == "desktop.read")
            {
                var ids = args["elementIds"]!.AsArray().Select(v => v!.GetValue<string>()).ToArray();
                var (window, elements) = _references.PeekElements(args.Str("snapshotId")!, ids);
                var workerReq = new JsonObject
                {
                    ["op"] = "read",
                    ["target"] = window.ToJson(),
                    ["elements"] = elements
                };
                if (args.Int("maxTextChars") is int budget) workerReq["maxTextChars"] = budget;
                result = await _worker(workerReq, cancel).ConfigureAwait(false);
                result["snapshotId"] = args.Str("snapshotId");
            }
            else if (op == "desktop.fill")
            {
                var fields = args["fields"]!.AsArray().OfType<JsonObject>().ToArray();
                var ids = fields.Select(f => f.Str("elementId")!).ToArray();
                var (window, elements) = _references.PeekElements(args.Str("snapshotId")!, ids);
                // Pre-validate every field before consuming the snapshot or starting a worker.
                var items = new JsonArray();
                for (int i = 0; i < fields.Length; i++)
                {
                    var field = fields[i];
                    var el = elements[i]!.AsObject();
                    string action = field.Str("action") ?? "set_value";
                    if (el.Bool("password") == true)
                        return JsonLine.Fail($"Refusing batch step {i} ({ids[i]}): password controls require the user's direct interaction.");
                    if (el["actions"] is not JsonArray offered || !offered.Any(v => v?.GetValue<string>() == action))
                        return JsonLine.Fail($"Action '{action}' was not offered by {ids[i]}. No steps were executed.");
                    var item = (JsonObject)field.DeepClone();
                    item["action"] = action;
                    item["element"] = el.DeepClone();
                    items.Add(item);
                }
                var workerReq = new JsonObject
                {
                    ["op"] = "fill",
                    ["target"] = window.ToJson(),
                    ["items"] = items,
                    ["verify"] = args.Bool("verify") ?? true,
                    ["stopOnModal"] = args.Bool("stopOnModal") ?? true
                };
                if (args.Int("budgetMs") is int budgetMs) workerReq["budgetMs"] = budgetMs;
                if (workerReq.ToJsonString().Length > DesktopWorker.MaxRequestChars)
                    return JsonLine.Fail($"Serialized batch request exceeds the {DesktopWorker.MaxRequestChars}-character worker limit. Split the fields into smaller batches; no steps were executed.");
                _references.TakeElements(args.Str("snapshotId")!, ids);
                _references.InvalidateObservations();
                result = await _worker(workerReq, cancel).ConfigureAwait(false);
                if (result.Bool("ok") == false)
                {
                    result["summary"] = DesktopPresentation.Summary(result);
                    var failed = JsonLine.Fail(result.Str("summary") ?? "Batch fill stopped before completion.");
                    failed["errorCode"] = result.Str("reason") ?? "batch_stopped";
                    failed["result"] = result;
                    return failed;
                }
            }
            else if (op == "desktop.find")
            {
                string windowId = args.Str("windowId")!;
                var window = _references.Window(windowId);
                args["target"] = window.ToJson();
                args["op"] = "find";
                result = await _worker(args, cancel).ConfigureAwait(false);
                result["windowId"] = windowId;
                result["snapshotId"] = _references.RememberObservation(window, result["elements"]!.AsArray());
                result["expiresInSeconds"] = 90;
                foreach (var element in result["elements"]!.AsArray().OfType<JsonObject>())
                {
                    element.Remove("path"); element.Remove("runtimeId"); element.Remove("processId");
                }
            }
            else
            {
                string windowId = args.Str("windowId")!;
                var window = _references.Window(windowId);
                args["target"] = window.ToJson();
                args["op"] = op == "desktop.observe" ? "observe" : "window";
                if (op == "desktop.window") _references.InvalidateObservations();
                result = await _worker(args, cancel).ConfigureAwait(false);
                foreach (string key in new[] { "coveredBy", "topmostAbove" })
                    if (op == "desktop.window" && result.Obj(key) is { } covering && covering.Obj("target") is { } coveringTarget)
                    {
                        covering["windowId"] = _references.RememberWindow(WindowTarget.FromJson(coveringTarget));
                        covering.Remove("target");
                    }
                if (op == "desktop.observe")
                {
                    result["windowId"] = windowId;
                    result["snapshotId"] = _references.RememberObservation(window, result["elements"]!.AsArray());
                    result["expiresInSeconds"] = 90;
                    foreach (var element in result["elements"]!.AsArray().OfType<JsonObject>())
                    {
                        element.Remove("path"); element.Remove("runtimeId"); element.Remove("processId");
                    }
                    if (args.Bool("includeScreenshot") ?? true)
                    {
                        try
                        {
                            // UIA remains useful if RDP suppresses the display. Never open the parent viewer here.
                            var shot = ScreenCapture.Capture(
                                args.Int("maxWidth") ?? 1280,
                                args.Str("format") ?? "jpeg",
                                args.Int("quality") ?? 80);
                            result["screenshot"] = new JsonObject
                            {
                                ["data"] = Convert.ToBase64String(shot.Bytes), ["mimeType"] = shot.MimeType,
                                ["width"] = shot.Width, ["height"] = shot.Height,
                                ["sourceWidth"] = shot.SourceWidth, ["sourceHeight"] = shot.SourceHeight
                            };
                        }
                        catch (Exception ex)
                        {
                            result["screenshotError"] = "Seat capture unavailable: " + ex.Message
                                + " No foreground fallback was used. Use control actions from this tree; do not guess pixel coordinates.";
                        }
                    }
                }
            }
            result["summary"] = DesktopPresentation.Summary(result);
            return JsonLine.Ok(result);
        }
        finally { _gate.Release(); }
    }

    private async Task<(bool Ok, JsonObject Payload, WindowTarget? Window)> ObserveRawForWaitAsync(string windowId, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            var window = _references.Window(windowId);
            var workerReq = new JsonObject
            {
                ["op"] = "observe",
                ["target"] = window.ToJson(),
                ["includeScreenshot"] = false,
                ["maxElements"] = 500,
                ["maxDepth"] = 20
            };
            var raw = await _worker(workerReq, cancel).ConfigureAwait(false);
            return (true, raw, window);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or TimeoutException)
        {
            return (false, JsonLine.Fail(ex.Message), null);
        }
        finally { _gate.Release(); }
    }

    private JsonObject FinalizeWaitObservation(string windowId, WindowTarget window, JsonObject raw, bool registerSnapshot)
    {
        _gate.Wait();
        try
        {
            raw["windowId"] = windowId;
            if (registerSnapshot && raw["elements"] is JsonArray elements)
            {
                raw["snapshotId"] = _references.RememberObservation(window, elements);
                raw["expiresInSeconds"] = 90;
            }
            if (raw["elements"] is JsonArray arr)
            {
                foreach (var element in arr.OfType<JsonObject>())
                {
                    element.Remove("path"); element.Remove("runtimeId"); element.Remove("processId");
                }
            }
            raw["summary"] = DesktopPresentation.Summary(raw);
            return raw;
        }
        finally { _gate.Release(); }
    }
}
