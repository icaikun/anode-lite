using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using System.Windows.Automation.Provider;
using Anode.Core.Bridge;
using Anode.Core.Desktop;
using Anode.Mcp;

namespace Anode.Cli;

internal static class DesktopChecks
{
    private static void Require(bool test, string message) { if (!test) throw new InvalidOperationException(message); }
    private static void Rejected(Action action)
    {
        try { action(); } catch (InvalidOperationException) { return; } catch (ArgumentException) { return; }
        throw new InvalidOperationException("A stale or unknown reference was accepted.");
    }

    public static string References()
    {
        DateTime now = DateTime.UtcNow;
        var references = new DesktopReferences(() => now);
        var first = new WindowTarget(100, 50, 123);
        var reused = new WindowTarget(100, 51, 456);
        string one = references.RememberWindow(first), two = references.RememberWindow(reused);
        Require(one != two && references.Window(one) == first && references.Window(two) == reused, "Reused window handles shared an identity.");
        var elements = new JsonArray(new JsonObject { ["id"] = "e0", ["name"] = "Save" });
        string snapshot = references.RememberObservation(first, elements);
        Require(references.TakeElement(snapshot, "e0").Window == first, "Observation lost its window identity.");
        Rejected(() => references.TakeElement(snapshot, "e0"));
        snapshot = references.RememberObservation(first, elements);
        Rejected(() => references.TakeElement(snapshot, "e1"));
        Rejected(() => references.TakeElement(snapshot, "e0"));
        snapshot = references.RememberObservation(first, elements);
        now = now.AddSeconds(91);
        Rejected(() => references.TakeElement(snapshot, "e0"));
        now = now.AddMinutes(11);
        Rejected(() => references.Window(one));
        Require(Tools.ValidateArguments("seat_observe", new JsonObject { ["windowId"] = one, ["maxElements"] = 10000 }) is not null, "Unbounded inspection was accepted.");
        Require(Tools.ValidateArguments("seat_window", new JsonObject { ["windowId"] = one, ["action"] = "move" }) is not null, "Incomplete window move was accepted.");
        Require(Tools.ValidateArguments("seat_element", new JsonObject { ["snapshotId"] = "s", ["elementId"] = "e0", ["action"] = "invoke", ["value"] = "bad" }) is not null, "Irrelevant action arguments were accepted.");
        Require(Tools.ValidateArguments("seat_element", new JsonObject { ["snapshotId"] = "s", ["elementId"] = "e0", ["action"] = "set_value", ["value"] = "" }) is null, "Clearing a value was rejected.");
        return "window reuse, expired/consumed references, observation limits and action arguments checked without desktop access";
    }

    public static async Task<string> Dispatch()
    {
        int actions = 0, workers = 0;
        var desktop = new DesktopTools((request, _) =>
        {
            workers++;
            return request.Str("op") switch
            {
                "windows" => Task.FromResult(new JsonObject { ["windows"] = new JsonArray(new JsonObject
                    { ["target"] = new WindowTarget(100, 50, 123).ToJson(), ["pid"] = 50, ["process"] = "fixture", ["title"] = "Fixture" }) }),
                "observe" => Task.FromResult(new JsonObject { ["elements"] = new JsonArray(new JsonObject
                    { ["id"] = "e0", ["name"] = "Save", ["path"] = new JsonArray(0), ["runtimeId"] = new JsonArray(1, 2), ["processId"] = 50 }) }),
                "element" => FailedAction(),
                _ => throw new InvalidOperationException("Unexpected worker call")
            };
            Task<JsonObject> FailedAction() { actions++; throw new TimeoutException("Action outcome unknown"); }
        });
        var invalid = await desktop.HandleAsync("desktop.observe", new JsonObject { ["windowId"] = "unknown", ["maxDepth"] = -1 });
        Require(invalid.Bool("ok") == false && workers == 0, "Invalid inspection started a worker.");
        var windows = (await desktop.HandleAsync("desktop.windows", new())).Obj("result")!["windows"]!.AsArray();
        string id = windows[0]!["windowId"]!.GetValue<string>();
        Require(windows[0]!["target"] is null, "Private HWND metadata escaped into the public result.");
        var observation = (await desktop.HandleAsync("desktop.observe", new() { ["windowId"] = id, ["includeScreenshot"] = false })).Obj("result")!;
        Require(observation["elements"]![0]!["path"] is null && observation["elements"]![0]!["runtimeId"] is null, "Private UIA references escaped into the public result.");
        var action = new JsonObject { ["snapshotId"] = observation.Str("snapshotId"), ["elementId"] = "e0", ["action"] = "invoke" };
        try { await desktop.HandleAsync("desktop.element", action); } catch (TimeoutException) { }
        try { await desktop.HandleAsync("desktop.element", action); } catch (InvalidOperationException) { }
        Require(actions == 1, "Timed-out input was replayed.");
        return "validation precedes workers, private references stay private, timed-out actions consume their observation";
    }

    public static string RaiseCoverage()
    {
        var target = new Rectangle(10, 10, 100, 100);
        var cover = new WindowAccess.ZOrderEntry(true, false, false, false, false, false, new Rectangle(20, 20, 100, 100));
        Require(WindowAccess.FirstCovering(target, false, [cover]) == 0, "An overlapping normal window was not reported.");
        var skipped = new List<WindowAccess.ZOrderEntry>
        {
            cover with { Visible = false }, cover with { Cloaked = true }, cover with { Minimized = true },
            cover with { OwnedByTarget = true }, cover with { ClickThrough = true },
            cover with { Frame = new Rectangle(200, 10, 100, 100) },
            cover with { Frame = new Rectangle(110, 10, 100, 100) }
        };
        Require(WindowAccess.FirstCovering(target, false, skipped) is null, "An excluded window or shared edge counted as coverage.");
        skipped.Add(cover);
        Require(WindowAccess.FirstCovering(target, false, skipped) == 7, "Skipped windows stopped the z-order walk.");
        skipped.Add(cover);
        Require(WindowAccess.FirstCovering(target, false, skipped) == 7, "The nearest covering window did not win.");
        Require(WindowAccess.FirstCovering(target, false, [cover with { Topmost = true }]) is null,
            "A normal raise was expected to pass the topmost band.");
        Require(WindowAccess.FirstCovering(target, true, [cover with { Topmost = true }]) == 0
            && WindowAccess.FirstCovering(target, true, [cover]) == 0, "A window above a topmost target was skipped.");
        // An always-on-top window no raise can pass is reported apart, so raised: true never hides it.
        var onTop = cover with { Topmost = true };
        Require(WindowAccess.FirstTopmostCovering(target, false, [onTop, cover]) == 0
            && WindowAccess.FirstCovering(target, false, [onTop, cover]) == 1, "An always-on-top cover was mixed up with a normal one.");
        Require(WindowAccess.FirstTopmostCovering(target, false, [cover, onTop with { Cloaked = true }, onTop with { Frame = new Rectangle(110, 10, 100, 100) }]) is null,
            "A normal, cloaked or edge-sharing window counted as an always-on-top cover.");
        Require(WindowAccess.FirstTopmostCovering(target, true, [onTop]) is null, "A topmost target reported a separate always-on-top cover.");
        Require(WindowAccess.FirstCovering(new Rectangle(10, 10, 0, 100), false, [cover]) is null
            && WindowAccess.FirstCovering(new Rectangle(10, 10, 100, 0), false, [cover]) is null
            && WindowAccess.FirstCovering(target, false, []) is null, "An empty frame or z-order reported coverage.");
        return "nearest overlapping window, visibility, cloaking, owners, overlays, stacking bands, always-on-top covers and frame edges checked without windows";
    }

    public static async Task<string> RaiseReply()
    {
        var target = new WindowTarget(100, 50, 123);
        var covering = new WindowTarget(200, 60, 456);
        var overlay = new WindowTarget(300, 70, 789);
        const string note = "Windows kept this window behind Fixture. Use action \"focus\" to bring it forward.";
        var plain = new JsonObject { ["requested"] = "raise", ["raised"] = true, ["note"] = "Raised; inspect again." };
        int actions = 0;
        var desktop = new DesktopTools((request, _) =>
        {
            if (request.Str("op") == "windows")
                return Task.FromResult(new JsonObject { ["windows"] = new JsonArray(new JsonObject { ["target"] = target.ToJson() }) });
            Require(request.Str("op") == "window", "Unexpected worker operation.");
            actions++;
            Require(WindowTarget.FromJson(request.Obj("target")!) == (actions == 2 ? covering : target),
                "The covering window ID did not resolve to its private target.");
            if (actions == 3)
                return Task.FromResult(new JsonObject
                {
                    ["requested"] = "raise", ["raised"] = true, ["note"] = "Raised, but an always-on-top window overlaps it.",
                    ["topmostAbove"] = new JsonObject { ["target"] = overlay.ToJson(), ["title"] = "Overlay", ["process"] = "overlay" }
                });
            return Task.FromResult(actions == 1 ? new JsonObject
            {
                ["requested"] = "raise", ["raised"] = false, ["note"] = note,
                ["coveredBy"] = new JsonObject
                {
                    ["target"] = covering.ToJson(), ["title"] = "Fixture", ["process"] = "fixture",
                    ["className"] = "X", ["foreground"] = true
                }
            } : (JsonObject)plain.DeepClone());
        });
        var windows = (await desktop.HandleAsync("desktop.windows", new())).Obj("result")!["windows"]!.AsArray();
        string id = windows[0]!["windowId"]!.GetValue<string>();
        var reply = (await desktop.HandleAsync("desktop.window", new() { ["windowId"] = id, ["action"] = "raise" })).Obj("result")!;
        var coveredBy = reply.Obj("coveredBy")!;
        string coveringId = coveredBy.Str("windowId") ?? throw new InvalidOperationException("Covering window has no public ID.");
        Require(!coveredBy.ContainsKey("target") && coveringId != id, "The covering window leaked or reused the wrong reference.");
        Require(reply.Str("requested") == "raise" && reply.Bool("raised") == false && reply.Str("summary") == note
            && reply.Str("note") == note, "The raise outcome or summary note was lost.");
        Require(coveredBy.Str("title") == "Fixture" && coveredBy.Str("process") == "fixture"
            && coveredBy.Str("className") == "X" && coveredBy.Bool("foreground") == true, "Covering window details were lost.");
        var uncovered = (await desktop.HandleAsync("desktop.window", new() { ["windowId"] = coveringId, ["action"] = "raise" })).Obj("result")!;
        Require(actions == 2 && uncovered.Str("summary") == plain.Str("note"), "The covering window ID or plain summary was not dispatched.");
        uncovered.Remove("summary");
        Require(JsonNode.DeepEquals(uncovered, plain), "A raise reply without coveredBy changed.");
        var under = (await desktop.HandleAsync("desktop.window", new() { ["windowId"] = id, ["action"] = "raise" })).Obj("result")!;
        var topmostAbove = under.Obj("topmostAbove")!;
        Require(actions == 3 && under.Bool("raised") == true && !topmostAbove.ContainsKey("target")
            && topmostAbove.Str("windowId") is { } overlayId && overlayId != id && overlayId != coveringId && topmostAbove.Str("title") == "Overlay",
            "An always-on-top cover leaked its private reference or lost its window ID.");
        return "covering and always-on-top targets become reusable public window IDs, details and summary notes survive, uncovered replies stay unchanged";
    }

    public static async Task<string> WorkerTimeout()
    {
        var info = new ProcessStartInfo(Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "[Console]::In.ReadLine() | Out-Null; Start-Sleep -Seconds 30" }) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start disposable timeout fixture.");
        var watch = Stopwatch.StartNew();
        try
        {
            await DesktopWorker.ExchangeAsync(process, new JsonObject { ["op"] = "element" }, TimeSpan.FromMilliseconds(250), default);
            throw new InvalidOperationException("Hung worker did not time out.");
        }
        catch (TimeoutException error) { Require(error.Message.Contains("may already"), "An uncertain action was reported as definitely unapplied."); }
        Require(process.WaitForExit(2000) && watch.Elapsed < TimeSpan.FromSeconds(4), "Worker was left running after its deadline.");
        return "hung subprocess terminated within deadline; uncertain action reported without replay";
    }

    public static string Presentation()
    {
        var parsed = DesktopWorker.ParseResult("{\"ok\":true,\"result\":{\"windows\":[]}}");
        Require(JsonLine.Ok(parsed).Obj("result") is not null, "Worker result could not be wrapped in the seat response.");
        var result = new JsonObject
        {
            ["window"] = new JsonObject { ["title"] = "<script>alert('title')</script>" },
            ["elements"] = new JsonArray(new JsonObject { ["id"] = "e0", ["role"] = "Edit", ["name"] = "<img onerror=bad>", ["text"] = "</script><script>bad()</script>", ["actions"] = new JsonArray("set_value") })
        };
        string html = DesktopPresentation.Html(result);
        Require(!html.Contains("<img onerror=bad>") && !html.Contains("<script>bad()") && html.Contains("&lt;img"), "Report failed to escape untrusted app text.");
        result["window"]!["title"] = "Unsafe\u001b[2J title";
        result["elements"]![0]!["toggleState"] = "On";
        result["elements"]![0]!["automationId"] = "Name" + (char)27 + "Box";
        result["elements"]![0]!["bounds"] = new JsonObject { ["x"] = -5, ["y"] = 20, ["width"] = 300, ["height"] = 24 };
        result["screenshot"] = new JsonObject { ["width"] = 640, ["height"] = 360, ["sourceWidth"] = 1920, ["sourceHeight"] = 1080 };
        string summary = DesktopPresentation.Summary(result);
        Require(!summary.Contains('\u001b') && summary.Contains("toggle: On"), "Summary lost control state or exposed terminal escape codes.");
        // Clients that receive only text still need wait selectors, pixel fallback and the capture scale.
        Require(summary.Contains("#Name Box @-5,20,300,24") && summary.Contains("Screenshot 640x360 (captured at 1920x1080)"),
            "Summary lost automation IDs, bounds or capture geometry.");
        return "HTML report escapes untrusted app text; text summary keeps automation IDs, bounds and capture geometry";
    }

    /// <summary>A hidden window, never shown, that answers UI Automation with its own provider.</summary>
    private abstract class HiddenWindow : NativeWindow, IRawElementProviderSimple
    {
        private const int WmGetObject = 0x003D, UiaRootObjectId = -25;
        public const int Quit = 0x8002; // WM_APP + 2

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmGetObject && (int)(long)m.LParam == UiaRootObjectId)
            {
                m.Result = AutomationInteropProvider.ReturnRawElementProvider(Handle, m.WParam, m.LParam, this);
                return;
            }
            if (m.Msg == Quit) { Application.ExitThread(); return; }
            base.WndProc(ref m);
        }

        public ProviderOptions ProviderOptions => ProviderOptions.ServerSideProvider;
        public abstract object? GetPatternProvider(int patternId);
        public abstract object? GetPropertyValue(int propertyId);
        public IRawElementProviderSimple HostRawElementProvider => AutomationInteropProvider.HostProviderFromHandle(Handle);
    }

    /// <summary>A control that says it is an AppBar (UIA control type 50040), as File Explorer's command bar does.</summary>
    private sealed class AppBarWindow : HiddenWindow
    {
        private const int AppBarControlTypeId = 50040;
        public override object? GetPatternProvider(int patternId) => null;
        public override object? GetPropertyValue(int propertyId) =>
            propertyId == AutomationElement.ControlTypeProperty.Id ? AppBarControlTypeId
            : propertyId == AutomationElement.NameProperty.Id ? "Command bar" : null;
    }

    /// <summary>
    /// A drop-down list, or a text field, that takes set_value the way it is told to: applies it, ignores it as Chrome's
    /// &lt;select&gt; does, applies it a moment later as Chrome's text fields do, reformats it, or goes away.
    /// </summary>
    private sealed class ValueWindow : HiddenWindow, IValueProvider
    {
        private volatile string _mode = "apply", _value = "Free";
        private volatile bool _sent, _field;
        public void Use(string mode, bool field = false) { _mode = mode; _field = field; _value = "Free"; _sent = false; }
        public override object? GetPatternProvider(int patternId) => patternId == ValuePattern.Pattern.Id ? this : null;
        public override object? GetPropertyValue(int propertyId) =>
            propertyId == AutomationElement.ControlTypeProperty.Id ? (_field ? ControlType.Edit.Id : ControlType.ComboBox.Id)
            : propertyId == AutomationElement.NameProperty.Id ? "Plan" : null;
        public bool IsReadOnly => false;
        public string Value => _mode == "vanish" && _sent ? throw new ElementNotAvailableException() : _value;
        public void SetValue(string value)
        {
            _sent = true;
            switch (_mode)
            {
                case "ignore": break;
                case "late": _ = Task.Delay(300).ContinueWith(_ => _value = value, TaskScheduler.Default); break;
                case "reformat": _value = value.ToUpperInvariant(); break;
                default: _value = value; break;
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// Runs a check against a hidden window of this process on its own STA thread. The window is this process's, so it
    /// passes the seat's session checks; the check runs off that thread, since UI Automation must not run on an STA
    /// thread, as in the seat's worker.
    /// </summary>
    private static string Hosted(HiddenWindow window, string caption, Func<WindowTarget, string> check)
    {
        using var created = new ManualResetEventSlim();
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try { window.CreateHandle(new CreateParams { Caption = caption, Style = unchecked((int)0x80000000) }); } // WS_POPUP, never visible
            catch (Exception ex) { failed = ex; created.Set(); return; }
            created.Set();
            Application.Run();
            window.DestroyHandle();
        }) { IsBackground = true, Name = caption };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Require(created.Wait(5000) && failed is null, "the check's hidden window was not created: " + failed?.Message);
        try
        {
            var target = WindowAccess.Identify(window.Handle);
            return Task.Run(() => check(target)).WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        }
        finally
        {
            PostMessage(window.Handle, HiddenWindow.Quit, IntPtr.Zero, IntPtr.Zero);
            thread.Join(5000);
        }
    }

    private static JsonObject Root(JsonObject observation) => observation["elements"]?.AsArray().FirstOrDefault()?.AsObject()
        ?? throw new InvalidOperationException("the observation has no elements: " + observation.ToJsonString());

    public static string UnknownControlTypes()
    {
        Require(AccessibilityReader.Role(ControlType.Button) == "Button", "a known control type lost its name");
        return Hosted(new AppBarWindow(), "Anode unknown control type check", target =>
        {
            var root = Root(AccessibilityReader.Observe(target, new JsonObject { ["maxDepth"] = 1 }));
            string expected = AccessibilityReader.Role(ControlType.LookupById(50040));
            Require(root.Str("role") == expected && root.Str("name") == "Command bar",
                $"an AppBar control was described as {root.Str("role")} \"{root.Str("name")}\", not {expected} \"Command bar\"");
            // Acting on it compares the role again; an action it doesn't offer must be refused after that comparison.
            try
            {
                AccessibilityReader.Act(target, root, new JsonObject { ["action"] = "invoke" });
                throw new InvalidOperationException("an action the control does not offer was performed");
            }
            catch (InvalidOperationException error) when (error.Message.Contains("not offered", StringComparison.Ordinal)) { }
            return $"a control type .NET's client can't name (AppBar, as in File Explorer) is observed as {expected}, and actions on it reach their checks";
        });
    }

    public static string IgnoredValues()
    {
        var window = new ValueWindow();
        return Hosted(window, "Anode set_value check", target =>
        {
            var list = Root(AccessibilityReader.Observe(target, new JsonObject { ["maxDepth"] = 0 }));
            Require(list["actions"]!.AsArray().Any(action => action?.GetValue<string>() == "set_value"), "the list does not offer set_value");
            JsonObject Set(string mode, JsonObject? control = null)
            {
                window.Use(mode, field: control is not null);
                return AccessibilityReader.Act(target, control ?? list, new JsonObject { ["action"] = "set_value", ["value"] = "Team" });
            }
            foreach (string mode in new[] { "apply", "late" })
            {
                var done = Set(mode);
                Require(done.Str("performed") == "set_value" && done["value"] is null && window.Value == "Team",
                    $"a value the control {(mode == "late" ? "applied a moment later" : "applied")} was reported as {done.ToJsonString()}");
            }
            var reformatted = Set("reformat");
            Require(reformatted.Str("performed") == "set_value" && reformatted.Str("value") == "TEAM"
                && DesktopPresentation.Summary(reformatted).EndsWith("It now reads: \"TEAM\"", StringComparison.Ordinal),
                "a value the control reformatted was not reported as it now reads: " + reformatted.ToJsonString());
            var watch = Stopwatch.StartNew();
            try
            {
                var ignored = Set("ignore");
                throw new InvalidOperationException("a value the control ignored was reported as " + ignored.ToJsonString());
            }
            catch (InvalidOperationException error) when (error.Message.Contains("still showed its old value", StringComparison.Ordinal))
            {
                // Errors are logged, so the message must not quote the control's text; a list gets the way to choose.
                Require(!error.Message.Contains("Free", StringComparison.Ordinal) && error.Message.Contains("expand the list", StringComparison.Ordinal),
                    "the failure quoted the control's text or left out the drop-down advice: " + error.Message);
            }
            Require(watch.ElapsedMilliseconds >= AccessibilityReader.SetValueSettleMs - 100,
                "an ignored value was refused before the control had time to apply it");
            // The value went out before the control went away, so that must not read as "nothing happened".
            var unread = Set("vanish");
            Require(unread.Str("performed") == "set_value" && unread.Str("note")!.Contains("could not be read back", StringComparison.Ordinal),
                "a control that went away after set_value was reported as " + unread.ToJsonString());
            window.Use("ignore", field: true);
            var field = Root(AccessibilityReader.Observe(target, new JsonObject { ["maxDepth"] = 0 }));
            try
            {
                var ignored = Set("ignore", field);
                throw new InvalidOperationException("a value the text field ignored was reported as " + ignored.ToJsonString());
            }
            catch (InvalidOperationException error) when (error.Message.Contains("still showed its old value", StringComparison.Ordinal))
            {
                Require(!error.Message.Contains("expand the list", StringComparison.Ordinal), "a text field was told to expand a list: " + error.Message);
            }
            return "set_value reads the control back: an ignored value (as Chrome's <select>) fails instead of reporting performed; applied, late and reformatted values pass";
        });
    }

    /// <summary>
    /// A window whose tree repeats controls. The window lists A and D; A lists B and C; C lists A, its own parent, so
    /// its children are A and D again (a loop, as Chrome's window appeared below itself while a &lt;select&gt; list
    /// was open); D lists a second provider with B's runtime ID, then E, which says E is its own next sibling.
    /// </summary>
    private sealed class LoopWindow : HiddenWindow, IRawElementProviderFragmentRoot
    {
        public readonly LoopNode A, B, C, D, B2, E;
        public LoopWindow()
        {
            A = new(this, 1, "A"); B = new(this, 2, "B"); C = new(this, 3, "C"); D = new(this, 4, "D");
            B2 = new(this, 2, "B"); E = new(this, 5, "E");
            (A.Parent, A.Next, A.FirstChild, A.LastChild) = (this, D, B, C);
            (D.Parent, D.Previous, D.FirstChild, D.LastChild) = (this, A, B2, E);
            (B.Parent, B.Next) = (A, C);
            (C.Parent, C.Previous, C.FirstChild, C.LastChild) = (A, B, A, A);
            (B2.Parent, B2.Next) = (D, E);
            (E.Parent, E.Previous, E.Next) = (D, B2, E);
        }
        public override object? GetPatternProvider(int patternId) => null;
        public override object? GetPropertyValue(int propertyId) => null;
        public System.Windows.Rect BoundingRectangle => System.Windows.Rect.Empty;
        public IRawElementProviderFragmentRoot FragmentRoot => this;
        public IRawElementProviderSimple[]? GetEmbeddedFragmentRoots() => null;
        public int[]? GetRuntimeId() => null; // the window's own, from its handle
        public IRawElementProviderFragment? Navigate(NavigateDirection direction) =>
            direction == NavigateDirection.FirstChild ? A : direction == NavigateDirection.LastChild ? D : null;
        public void SetFocus() { }
        public IRawElementProviderFragment? ElementProviderFromPoint(double x, double y) => null;
        public IRawElementProviderFragment? GetFocus() => null;
    }

    private sealed class LoopNode(LoopWindow window, int id, string name) : IRawElementProviderFragment, IInvokeProvider
    {
        public IRawElementProviderFragment? Parent, FirstChild, LastChild, Next, Previous;
        public int Invoked;
        public ProviderOptions ProviderOptions => ProviderOptions.ServerSideProvider;
        public object? GetPatternProvider(int patternId) => patternId == InvokePattern.Pattern.Id ? this : null;
        public object? GetPropertyValue(int propertyId) =>
            propertyId == AutomationElement.ControlTypeProperty.Id ? ControlType.Button.Id
            : propertyId == AutomationElement.NameProperty.Id ? name
            : propertyId == AutomationElement.IsEnabledProperty.Id ? true : null;
        public IRawElementProviderSimple? HostRawElementProvider => null;
        public System.Windows.Rect BoundingRectangle => System.Windows.Rect.Empty;
        public IRawElementProviderFragmentRoot FragmentRoot => window;
        public IRawElementProviderSimple[]? GetEmbeddedFragmentRoots() => null;
        public int[] GetRuntimeId() => new[] { AutomationInteropProvider.AppendRuntimeId, id };
        public IRawElementProviderFragment? Navigate(NavigateDirection direction) => direction switch
        {
            NavigateDirection.Parent => Parent, NavigateDirection.FirstChild => FirstChild, NavigateDirection.LastChild => LastChild,
            NavigateDirection.NextSibling => Next, NavigateDirection.PreviousSibling => Previous, _ => null
        };
        public void SetFocus() { }
        public void Invoke() => Interlocked.Increment(ref Invoked);
    }

    public static string RepeatedElements()
    {
        var window = new LoopWindow();
        return Hosted(window, "Anode repeated elements check", target =>
        {
            // Six controls, and a budget of seven: repeats must not use it up.
            var observation = AccessibilityReader.Observe(target, new JsonObject { ["maxDepth"] = 6, ["maxElements"] = 7, ["includeOffscreen"] = true });
            var elements = observation["elements"]!.AsArray().OfType<JsonObject>().ToList();
            string names = string.Join(",", elements.Skip(1).Select(element => element.Str("name")));
            Require(names == "A,D,B,C,E" && observation.Bool("truncated") == false,
                $"a tree that repeats controls was observed as {names} (truncated: {observation.Bool("truncated")}), not A,D,B,C,E once each");
            Require(observation.Int("skippedRepeats") == 3 && DesktopPresentation.Summary(observation).Contains("Skipped 3 control(s)", StringComparison.Ordinal),
                "the observation did not report the 3 repeats it skipped: " + observation.ToJsonString());
            // Nothing was hidden, so a wait for a control to go away still matches.
            Require(observation["warnings"]!.AsArray().Count == 0
                && DesktopWait.Matches(observation, new JsonObject { ["name"] = "Spinner", ["state"] = "missing" }),
                "skipped repeats stopped a wait for a missing control from matching");
            // E's path counts the repeat before it, so an action still reaches the control that was observed.
            var e = elements.Single(element => element.Str("name") == "E");
            AccessibilityReader.Act(target, e, new JsonObject { ["action"] = "invoke" });
            Require(window.E.Invoked == 1 && new[] { window.A, window.B, window.B2, window.C, window.D }.All(node => node.Invoked == 0),
                "an action reached the wrong control");
            return "a control the app lists again, below itself (Chrome with a <select> open) or under a second parent, is observed once, without using the budget; waits and actions still work";
        });
    }

    public static async Task<string> FindReadFillAndLayoutGuard()
    {
        // 1. Layout Guard fingerprint determinism & mutation sensitivity
        var s = new Size(1920, 1080);
        var w1 = (100L, 50, new Rectangle(10, 20, 800, 600), true, false);
        var w2 = (200L, 60, new Rectangle(50, 50, 400, 300), false, false);
        string f1 = WindowAccess.ComputeLayoutFingerprint(s, [w1, w2]);
        string f1Again = WindowAccess.ComputeLayoutFingerprint(s, [w1, w2]);
        string fMoved = WindowAccess.ComputeLayoutFingerprint(s, [(100L, 50, new Rectangle(11, 20, 800, 600), true, false), w2]);
        string fResized = WindowAccess.ComputeLayoutFingerprint(new Size(1280, 720), [w1, w2]);
        Require(f1.StartsWith("f_", StringComparison.Ordinal) && f1 == f1Again && f1 != fMoved && f1 != fResized,
            "Layout Guard fingerprint failed determinism or change detection.");

        // 2. Schema validation for seat_find, seat_read, seat_fill, seat_screenshot region & seat_click frameId
        Require(Tools.ValidateArguments("seat_find", new JsonObject { ["windowId"] = "w1" }) is not null, "seat_find accepted empty filters.");
        Require(Tools.ValidateArguments("seat_find", new JsonObject { ["windowId"] = "w1", ["role"] = "Edit" }) is null, "seat_find rejected valid filter.");
        Require(Tools.ValidateArguments("seat_read", new JsonObject { ["snapshotId"] = "s1", ["elementIds"] = new JsonArray() }) is not null, "seat_read accepted empty elementIds.");
        Require(Tools.ValidateArguments("seat_read", new JsonObject { ["snapshotId"] = "s1", ["elementIds"] = new JsonArray("e0") }) is null, "seat_read rejected valid args.");
        Require(Tools.ValidateArguments("seat_fill", new JsonObject { ["snapshotId"] = "s1", ["fields"] = new JsonArray(new JsonObject { ["elementId"] = "e0" }) }) is not null, "seat_fill accepted set_value without value.");
        Require(Tools.ValidateArguments("seat_fill", new JsonObject { ["snapshotId"] = "s1", ["fields"] = new JsonArray(new JsonObject { ["elementId"] = "e0", ["value"] = "ok" }) }) is null, "seat_fill rejected valid batch.");
        Require(Tools.ValidateArguments("seat_screenshot", new JsonObject { ["x"] = 10, ["y"] = 20 }) is not null, "seat_screenshot accepted partial crop region.");
        Require(Tools.ValidateArguments("seat_screenshot", new JsonObject { ["x"] = 10, ["y"] = 20, ["width"] = 200, ["height"] = 100 }) is null, "seat_screenshot rejected valid crop region.");
        Require(Tools.ValidateArguments("seat_click", new JsonObject { ["x"] = 10, ["y"] = 20, ["frameId"] = f1 }) is null, "seat_click rejected valid frameId.");

        // 3. DesktopTools dispatch: find -> non-consuming read -> password-rejecting fill -> batch fill consuming snapshot
        int workerCalls = 0;
        var desktop = new DesktopTools((request, _) =>
        {
            workerCalls++;
            return request.Str("op") switch
            {
                "windows" => Task.FromResult(new JsonObject
                {
                    ["windows"] = new JsonArray(new JsonObject { ["target"] = new WindowTarget(100, 50, 123).ToJson(), ["pid"] = 50, ["process"] = "app", ["title"] = "Form" })
                }),
                "find" => Task.FromResult(new JsonObject
                {
                    ["elements"] = new JsonArray(
                        new JsonObject { ["id"] = "e0", ["role"] = "Edit", ["name"] = "User", ["password"] = false, ["actions"] = new JsonArray("set_value"), ["path"] = new JsonArray(0), ["runtimeId"] = new JsonArray(1), ["processId"] = 50 },
                        new JsonObject { ["id"] = "e1", ["role"] = "Edit", ["name"] = "Secret", ["password"] = true, ["actions"] = new JsonArray("set_value"), ["path"] = new JsonArray(1), ["runtimeId"] = new JsonArray(2), ["processId"] = 50 },
                        new JsonObject { ["id"] = "e2", ["role"] = "CheckBox", ["name"] = "Agree", ["password"] = false, ["actions"] = new JsonArray("toggle"), ["path"] = new JsonArray(2), ["runtimeId"] = new JsonArray(3), ["processId"] = 50 })
                }),
                "read" => Task.FromResult(new JsonObject
                {
                    ["read"] = new JsonArray(new JsonObject { ["id"] = "e0", ["role"] = "Edit", ["name"] = "User", ["text"] = "Alice", ["stale"] = false })
                }),
                "fill" => Task.FromResult(new JsonObject
                {
                    ["ok"] = true, ["completed"] = 2, ["total"] = 2, ["remaining"] = 0,
                    ["results"] = new JsonArray(
                        new JsonObject { ["elementId"] = "e0", ["action"] = "set_value", ["performed"] = true },
                        new JsonObject { ["elementId"] = "e2", ["action"] = "toggle", ["performed"] = true }),
                    ["note"] = "Completed 2/2 batch action(s)."
                }),
                _ => throw new InvalidOperationException("Unexpected worker op: " + request.Str("op"))
            };
        });
        string wid = (await desktop.HandleAsync("desktop.windows", new())).Obj("result")!["windows"]![0]!["windowId"]!.GetValue<string>();
        var found = (await desktop.HandleAsync("desktop.find", new() { ["windowId"] = wid, ["role"] = "Edit" })).Obj("result")!;
        string sid = found.Str("snapshotId")!;
        Require(found["screenshot"] is null && found["elements"]![0]!["path"] is null, "seat_find leaked private references or took a screenshot.");

        // Non-consuming read preserves snapshotId
        var readRes = (await desktop.HandleAsync("desktop.read", new() { ["snapshotId"] = sid, ["elementIds"] = new JsonArray("e0") })).Obj("result")!;
        Require(readRes["read"]![0]!["text"]!.GetValue<string>() == "Alice", "seat_read did not return live text.");

        // Refusing password element happens BEFORE worker starts and preserves snapshot
        int beforePwd = workerCalls;
        var pwdFail = await desktop.HandleAsync("desktop.fill", new()
        {
            ["snapshotId"] = sid,
            ["fields"] = new JsonArray(new JsonObject { ["elementId"] = "e1", ["value"] = "123" })
        });
        Require(pwdFail.Bool("ok") == false && workerCalls == beforePwd, "seat_fill started a worker for a password control.");

        // Valid batch fill executes in 1 worker call and consumes snapshot
        var fillRes = (await desktop.HandleAsync("desktop.fill", new()
        {
            ["snapshotId"] = sid,
            ["fields"] = new JsonArray(
                new JsonObject { ["elementId"] = "e0", ["value"] = "Bob" },
                new JsonObject { ["elementId"] = "e2", ["action"] = "toggle" })
        })).Obj("result")!;
        Require(fillRes.Bool("ok") == true && fillRes.Int("completed") == 2, "seat_fill failed valid batch.");
        Rejected(() => desktop.HandleAsync("desktop.read", new() { ["snapshotId"] = sid, ["elementIds"] = new JsonArray("e0") }).GetAwaiter().GetResult());

        // 4. Live UIA Find + Read + Fill on Hosted LoopWindow
        var window = new LoopWindow();
        Hosted(window, "Anode find/read/fill live UIA check", target =>
        {
            var findRes = AccessibilityReader.Find(target, new JsonObject { ["nameContains"] = "E", ["role"] = "Button", ["includeOffscreen"] = true });
            var matched = findRes["elements"]!.AsArray().OfType<JsonObject>().ToList();
            Require(matched.Count == 1 && matched[0].Str("name") == "E", "Live UIA Find did not return exact single match.");
            var readLive = AccessibilityReader.Read(target, new JsonArray(matched[0].DeepClone()), new JsonObject());
            Require(readLive["read"]![0]!["stale"]!.GetValue<bool>() == false && readLive["read"]![0]!["name"]!.GetValue<string>() == "E",
                "Live UIA Read failed on matched reference.");
            var fillItems = new JsonArray(new JsonObject { ["elementId"] = "e0", ["action"] = "invoke", ["element"] = matched[0].DeepClone() });
            var fillLive = AccessibilityReader.Fill(target, fillItems, new JsonObject { ["stopOnModal"] = false });
            Require(fillLive.Bool("ok") == true && fillLive.Int("completed") == 1 && window.E.Invoked == 1,
                "Live UIA Fill did not invoke target control once.");
            var findLimited = AccessibilityReader.Find(target, new JsonObject { ["role"] = "Button", ["limit"] = 1, ["includeOffscreen"] = true });
            Require(findLimited["elements"]!.AsArray().Count == 1 && findLimited.Bool("truncated") == true,
                "Live UIA Find did not mark truncated=true when limit stopped traversal early.");
            return "ok";
        });
        // 5. Stopped batch propagates as outer ok=false with errorCode and partial result
        var stoppingDesktop = new DesktopTools((request, _) => request.Str("op") switch
        {
            "windows" => Task.FromResult(new JsonObject { ["windows"] = new JsonArray(new JsonObject { ["target"] = new WindowTarget(100, 50, 123).ToJson(), ["pid"] = 50, ["process"] = "app", ["title"] = "Form" }) }),
            "find" => Task.FromResult(new JsonObject { ["elements"] = new JsonArray(new JsonObject { ["id"] = "e0", ["role"] = "Edit", ["name"] = "A", ["password"] = false, ["actions"] = new JsonArray("set_value"), ["path"] = new JsonArray(0), ["runtimeId"] = new JsonArray(1), ["processId"] = 50 }) }),
            "fill" => Task.FromResult(new JsonObject { ["ok"] = false, ["completed"] = 0, ["total"] = 1, ["stoppedAt"] = 0, ["remaining"] = 1, ["reason"] = "modal_opened", ["results"] = new JsonArray(), ["note"] = "Modal opened." }),
            _ => throw new InvalidOperationException("Unexpected op")
        });
        string swid = (await stoppingDesktop.HandleAsync("desktop.windows", new())).Obj("result")!["windows"]![0]!["windowId"]!.GetValue<string>();
        string ssid = (await stoppingDesktop.HandleAsync("desktop.find", new() { ["windowId"] = swid, ["role"] = "Edit" })).Obj("result")!.Str("snapshotId")!;
        var stoppedReply = await stoppingDesktop.HandleAsync("desktop.fill", new() { ["snapshotId"] = ssid, ["fields"] = new JsonArray(new JsonObject { ["elementId"] = "e0", ["value"] = "x" }) });
        Require(stoppedReply.Bool("ok") == false && stoppedReply.Str("errorCode") == "modal_opened" && stoppedReply.Obj("result")?.Int("remaining") == 1,
            "Stopped batch did not propagate as outer error with errorCode and partial result.");

        // 6. seat_observe format/quality + seat_sequence validation checks
        Require(Tools.ValidateArguments("seat_observe", new JsonObject { ["windowId"] = "w1", ["format"] = "jpeg", ["quality"] = 75 }) is null,
            "Valid seat_observe jpeg format was rejected.");
        Require(Tools.ValidateArguments("seat_observe", new JsonObject { ["windowId"] = "w1", ["format"] = "webp" }) is not null,
            "Unsupported seat_observe format was accepted.");
        Require(Tools.ValidateArguments("seat_sequence", new JsonObject
        {
            ["frameId"] = "f_0123456789abcdef",
            ["steps"] = new JsonArray(
                new JsonObject { ["action"] = "click", ["x"] = 100, ["y"] = 200 },
                new JsonObject { ["action"] = "type", ["text"] = "hello" },
                new JsonObject { ["action"] = "key", ["keys"] = "enter" },
                new JsonObject { ["action"] = "wait", ["ms"] = 50 })
        }) is null, "Valid seat_sequence was rejected.");
        Require(Tools.ValidateArguments("seat_sequence", new JsonObject { ["steps"] = new JsonArray() }) is not null,
            "Empty seat_sequence steps was accepted.");
        Require(Tools.ValidateArguments("seat_sequence", new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["action"] = "click", ["x"] = 10 })
        }) is not null, "seat_sequence click with only x was accepted.");
        Require(Tools.ValidateArguments("seat_sequence", new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["action"] = "click", ["keys"] = "enter" })
        }) is not null, "seat_sequence accepted irrelevant keys field on click.");
        Require(Tools.ValidateArguments("seat_sequence", new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["action"] = "key", ["keys"] = "not_a_key_xyz" })
        }) is not null, "seat_sequence accepted an unknown key chord.");
        Require(Tools.ValidateArguments("seat_sequence", new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["action"] = "scroll", ["amount"] = 0 })
        }) is not null, "seat_sequence accepted zero scroll amount.");
        Require(Tools.ValidateArguments("seat_sequence", new JsonObject
        {
            ["budgetMs"] = 1000,
            ["steps"] = new JsonArray(new JsonObject { ["action"] = "wait", ["ms"] = 2000 })
        }) is not null, "seat_sequence accepted a wait longer than budgetMs.");
        Require(Tools.ValidateArguments("seat_sequence", new JsonObject
        {
            ["budgetMs"] = 10_000,
            ["steps"] = new JsonArray(new JsonObject { ["action"] = "type", ["text"] = new string('a', 200), ["perCharMs"] = 100 })
        }) is not null, "seat_sequence accepted impossible typing duration for its budget.");

        return "Layout Guard fingerprint, region crop, seat_observe format, seat_sequence validation, seat_find/seat_read/seat_fill dispatch, stopped-batch propagation and live UIA verified";
    }

    public static string ActValidation()
    {
        JsonObject Plan(params JsonObject[] steps) => new() { ["steps"] = new JsonArray(steps.Select(s => (JsonNode)s).ToArray()) };
        JsonObject Win(string process) => new() { ["process"] = process };
        JsonObject Ctl(string automationId) => new() { ["automationId"] = automationId };
        var valid = Plan(
            new JsonObject { ["action"] = "invoke", ["window"] = Win("notepad"), ["control"] = Ctl("Save") },
            new JsonObject { ["action"] = "wait_window", ["window"] = new JsonObject { ["titleContains"] = "Save As" }, ["state"] = "foreground", ["timeoutMs"] = 5000 },
            new JsonObject { ["action"] = "set_value", ["window"] = new JsonObject { ["titleContains"] = "Save As" }, ["control"] = Ctl("FileName"), ["value"] = "a.txt" },
            new JsonObject { ["action"] = "key", ["keys"] = "enter" },
            new JsonObject
            {
                ["action"] = "wait_control", ["window"] = Win("notepad"), ["control"] = Ctl("Status"), ["state"] = "exists",
                ["expect"] = new JsonObject { ["name"] = "Saved", ["enabled"] = true },
                ["read"] = new JsonArray("name", "value", "enabled")
            },
            new JsonObject { ["action"] = "wait_pixels", ["mode"] = "change_then_stable", ["region"] = new JsonObject { ["x"] = 0, ["y"] = 0, ["width"] = 100, ["height"] = 100 } },
            new JsonObject { ["action"] = "click", ["window"] = Win("notepad"), ["control"] = Ctl("Close") },
            new JsonObject { ["action"] = "set_toggle", ["window"] = Win("notepad"), ["control"] = Ctl("WordWrap"), ["on"] = true });
        Require(Tools.ValidateArguments("seat_act", valid) is null, "A valid seat_act plan was rejected: " + Tools.ValidateArguments("seat_act", valid));
        (JsonObject Plan, string Why)[] invalid =
        {
            (Plan(), "an empty plan"),
            (Plan(new JsonObject { ["action"] = "invoke", ["window"] = Win("notepad") }), "a UIA step without a control"),
            (Plan(new JsonObject { ["action"] = "invoke", ["window"] = new JsonObject(), ["control"] = Ctl("A") }), "an empty window selector"),
            (Plan(new JsonObject { ["action"] = "invoke", ["window"] = Win("notepad"), ["control"] = new JsonObject { ["includeOffscreen"] = true } }), "an empty control selector"),
            (Plan(new JsonObject { ["action"] = "click", ["x"] = 1, ["y"] = 2, ["window"] = Win("notepad"), ["control"] = Ctl("A") }), "a click with both coordinates and a target"),
            (Plan(new JsonObject { ["action"] = "set_value", ["window"] = Win("notepad"), ["control"] = Ctl("A") }), "set_value without value"),
            (Plan(new JsonObject { ["action"] = "set_toggle", ["window"] = Win("notepad"), ["control"] = Ctl("A") }), "set_toggle without on"),
            (Plan(new JsonObject { ["action"] = "wait_window", ["window"] = Win("notepad"), ["state"] = "exists" }), "a wait_window with a control state"),
            (Plan(new JsonObject { ["action"] = "wait_control", ["window"] = Win("notepad"), ["control"] = new JsonObject { ["textContains"] = "x" }, ["state"] = "missing" }), "missing proven by text"),
            (Plan(new JsonObject { ["action"] = "type", ["text"] = "x", ["control"] = Ctl("A") }), "a focus check without its window"),
            (Plan(new JsonObject { ["action"] = "key", ["keys"] = "not_a_key_xyz" }), "an unknown key"),
            (Plan(new JsonObject { ["action"] = "wait_ms", ["ms"] = 10, ["keys"] = "enter" }), "an irrelevant field"),
            (new JsonObject { ["budgetMs"] = 1000, ["steps"] = new JsonArray(new JsonObject { ["action"] = "wait_ms", ["ms"] = 2000 }) }, "a plan longer than its budget"),
            (new JsonObject { ["budgetMs"] = 5000, ["steps"] = new JsonArray(new JsonObject { ["action"] = "type", ["text"] = new string('a', 400), ["perCharMs"] = 100 }) }, "typing that cannot fit its budget"),
            (Plan(new JsonObject { ["action"] = "type", ["text"] = "a\tb", ["window"] = Win("notepad"), ["control"] = Ctl("A") }), "control-bound text with a Tab"),
            (Plan(new JsonObject { ["action"] = "wait_pixels", ["mode"] = "stable", ["quietMs"] = 3000, ["timeoutMs"] = 1000 }), "a quiet period longer than its timeout"),
            (new JsonObject { ["budgetMs"] = 1000, ["steps"] = new JsonArray(new JsonObject { ["action"] = "wait_ms", ["ms"] = 600 }, new JsonObject { ["action"] = "wait_pixels", ["quietMs"] = 500 }) }, "a settling wait that cannot fit its budget"),
            (Plan(new JsonObject { ["action"] = "wait_control", ["window"] = Win("notepad"), ["control"] = Ctl("A"), ["state"] = "missing", ["expect"] = new JsonObject { ["name"] = "x" } }), "wait_control missing with expect"),
            (Plan(new JsonObject { ["action"] = "wait_control", ["window"] = Win("notepad"), ["control"] = Ctl("A"), ["state"] = "missing", ["read"] = new JsonArray("name") }), "wait_control missing with read"),
            (Plan(new JsonObject { ["action"] = "wait_control", ["window"] = Win("notepad"), ["control"] = Ctl("A"), ["state"] = "exists", ["expect"] = new JsonObject() }), "wait_control with empty expect"),
            (Plan(new JsonObject { ["action"] = "wait_control", ["window"] = Win("notepad"), ["control"] = Ctl("A"), ["state"] = "enabled", ["expect"] = new JsonObject { ["enabled"] = false } }), "wait_control enabled contradicting expect.enabled=false"),
            (Plan(new JsonObject { ["action"] = "wait_control", ["window"] = Win("notepad"), ["control"] = Ctl("A"), ["state"] = "disabled", ["expect"] = new JsonObject { ["enabled"] = true } }), "wait_control disabled contradicting expect.enabled=true"),
            (Plan(new JsonObject { ["action"] = "wait_control", ["window"] = Win("notepad"), ["control"] = Ctl("A"), ["state"] = "exists", ["read"] = new JsonArray("name", "name") }), "wait_control with duplicate read fields"),
            (Plan(new JsonObject { ["action"] = "wait_control", ["window"] = Win("notepad"), ["control"] = Ctl("A"), ["state"] = "exists", ["expect"] = new JsonObject { ["toggleState"] = "Yes" } }), "wait_control with invalid toggleState")
        };
        foreach (var (plan, why) in invalid)
            Require(Tools.ValidateArguments("seat_act", plan) is not null, $"seat_act accepted {why}.");

        // Exact assertion semantics: empty string matches "", missing/unavailable fails, and >1000-char values compare unclipped while ActualJson clips.
        var emptyRaw = new Dictionary<string, object>(StringComparer.Ordinal) { ["value"] = "" };
        Require(AccessibilityReader.ExpectMatches(new JsonObject { ["value"] = "" }, emptyRaw), "Empty value failed to match expect.value=''.");
        Require(!AccessibilityReader.ExpectMatches(new JsonObject { ["name"] = "" }, emptyRaw), "Unavailable name matched expect.name=''.");
        string longVal = new string('x', 1200) + "TAIL";
        var longRaw = new Dictionary<string, object>(StringComparer.Ordinal) { ["value"] = longVal, ["enabled"] = true };
        Require(AccessibilityReader.ExpectMatches(new JsonObject { ["value"] = longVal, ["enabled"] = true }, longRaw), "Long unclipped value did not match.");
        Require(!AccessibilityReader.ExpectMatches(new JsonObject { ["value"] = new string('x', 1200) + "DIFF" }, longRaw), "Long value tail mismatch was ignored.");
        var clipped = AccessibilityReader.ActualJson(longRaw, new[] { "value", "enabled" });
        Require(clipped.Str("value")?.Length == 1000 && clipped.Bool("truncated") == true && clipped.Bool("enabled") == true, "ActualJson did not clip long value with truncated=true.");

        return $"1 valid 8-step plan accepted; {invalid.Length} invalid plans refused; exact empty/long/unavailable assertion semantics verified";
    }

    public static async Task<string> WorkerWarmReuse()
    {
        static ProcessStartInfo LoopFactory()
        {
            var info = new ProcessStartInfo(Core.Util.Env.ExecutablePath)
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new System.Text.UTF8Encoding(false),
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            info.ArgumentList.Add("__desktop-worker");
            info.ArgumentList.Add("--selftest-loop");
            return info;
        }

        using var client = new DesktopWorkerClient(LoopFactory, maxRequests: 10, maxResponseChars: 16_384);
        // 1. Consecutive calls reuse the same PID, and heavy stderr output never deadlocks.
        var r1 = await client.CallAsync(new JsonObject { ["op"] = "observe", ["stderrFloodLines"] = 300 }, TimeSpan.FromSeconds(5), default);
        var r2 = await client.CallAsync(new JsonObject { ["op"] = "find" }, TimeSpan.FromSeconds(5), default);
        int pid1 = r1.Int("pid") ?? 0, pid2 = r2.Int("pid") ?? 0;
        Require(pid1 > 0 && pid1 == pid2 && r1.Int("seq") == 1 && r2.Int("seq") == 2,
            $"Warm worker did not reuse PID ({pid1} vs {pid2}).");

        // 2. Hung call times out cleanly, kills only that generation, reports uncertainty, and next call spawns a fresh PID.
        bool timedOut = false;
        try { await client.CallAsync(new JsonObject { ["op"] = "element", ["delayMs"] = 10_000 }, TimeSpan.FromMilliseconds(250), default); }
        catch (TimeoutException ex) { timedOut = ex.Message.Contains("may already"); }
        Require(timedOut, "Warm worker timeout did not trigger with uncertain-action message.");

        var r3 = await client.CallAsync(new JsonObject { ["op"] = "observe" }, TimeSpan.FromSeconds(5), default);
        int pid3 = r3.Int("pid") ?? 0;
        Require(pid3 > 0 && pid3 != pid1 && r3.Int("seq") == 1, $"Worker did not respawn after timeout ({pid3} vs {pid1}).");

        // 3. Half-line EOF discards cleanly and respawns on next call.
        bool failedHalf = false;
        try { await client.CallAsync(new JsonObject { ["op"] = "observe", ["halfLineExit"] = true }, TimeSpan.FromSeconds(5), default); }
        catch (InvalidOperationException) { failedHalf = true; }
        Require(failedHalf, "Half-line exit did not raise an invalid-result error.");
        var r4 = await client.CallAsync(new JsonObject { ["op"] = "observe" }, TimeSpan.FromSeconds(5), default);
        int pid4 = r4.Int("pid") ?? 0;
        Require(pid4 > 0 && pid4 != pid3, "Worker did not respawn after half-line EOF.");

        // 4. Oversized response aborts mid-stream and respawns cleanly on next call.
        bool failedOversize = false;
        try { await client.CallAsync(new JsonObject { ["op"] = "observe", ["oversizeChars"] = 40_000 }, TimeSpan.FromSeconds(5), default); }
        catch (InvalidOperationException ex) { failedOversize = ex.Message.Contains("size limit"); }
        Require(failedOversize, "Oversized worker response did not abort at size limit.");
        var r5 = await client.CallAsync(new JsonObject { ["op"] = "observe" }, TimeSpan.FromSeconds(5), default);
        int pid5 = r5.Int("pid") ?? 0;
        Require(pid5 > 0 && pid5 != pid4, "Worker did not respawn after oversized response.");

        // 4b. Active focus watch survives request-count and lifetime boundaries on the same PID, rotates on stop,
        //     and a follow-up stop after discard returns watch_lost without spawning a worker.
        using (var watchClient = new DesktopWorkerClient(LoopFactory, maxRequests: 2, maxLifetime: TimeSpan.FromMilliseconds(150), maxResponseChars: 16_384))
        {
            var w0 = await watchClient.CallAsync(new JsonObject { ["op"] = "observe" }, TimeSpan.FromSeconds(5), default);
            int wPid = w0.Int("pid") ?? 0;
            var wStart = await watchClient.CallAsync(new JsonObject { ["op"] = "act_focus_watch", ["phase"] = "start", ["watchId"] = 99L }, TimeSpan.FromSeconds(5), default);
            Require(wStart.Int("pid") == wPid && wStart["watchId"]?.GetValue<long>() == 99L, "Focus watch start did not stay on warm worker.");
            await Task.Delay(200);
            var wCheck = await watchClient.CallAsync(new JsonObject { ["op"] = "act_focus_watch", ["phase"] = "check", ["watchId"] = 99L }, TimeSpan.FromSeconds(5), default);
            Require(wCheck.Bool("focused") == true && wCheck.Int("pid") == wPid, "Focus watch check rotated across count/lifetime boundary.");
            var wStop = await watchClient.CallAsync(new JsonObject { ["op"] = "act_focus_watch", ["phase"] = "stop", ["watchId"] = 99L }, TimeSpan.FromSeconds(5), default);
            Require(wStop.Bool("focused") == true && wStop.Int("pid") == wPid, "Focus watch stop did not run on the original worker.");
            var wLost = await watchClient.CallAsync(new JsonObject { ["op"] = "act_focus_watch", ["phase"] = "stop", ["watchId"] = 99L }, TimeSpan.FromSeconds(5), default);
            Require(wLost.Bool("focused") == false && wLost.Str("reason") == "watch_lost" && wLost["pid"] is null,
                "Focus watch stop after rotation spawned a worker instead of returning watch_lost.");
            var wAfter = await watchClient.CallAsync(new JsonObject { ["op"] = "observe" }, TimeSpan.FromSeconds(5), default);
            Require((wAfter.Int("pid") ?? 0) != wPid, "Worker did not rotate after focus watch stopped.");
        }

        // 5. Fast wait registers zero snapshots on misses (proving 16 existing snapshot slots are never evicted)
        //    and registers exactly one fresh snapshot on match.
        int polls = 0;
        bool returnReady = false;
        var waitDesktop = new DesktopTools((req, _) =>
        {
            if (req.Str("op") == "windows")
                return Task.FromResult(new JsonObject { ["windows"] = new JsonArray(new JsonObject { ["target"] = new WindowTarget(100, 50, 123).ToJson(), ["pid"] = 50, ["process"] = "app", ["title"] = "Wait" }) });
            if (req.Str("op") == "read")
                return Task.FromResult(new JsonObject { ["read"] = new JsonArray(new JsonObject { ["elementId"] = "e0", ["name"] = "Seed", ["stale"] = false }) });
            if (req.Str("op") == "find")
                return Task.FromResult(new JsonObject { ["window"] = new JsonObject { ["title"] = "Wait" }, ["elements"] = new JsonArray(new JsonObject { ["id"] = "e0", ["role"] = "Button", ["name"] = "Seed", ["path"] = new JsonArray(0), ["runtimeId"] = new JsonArray(1), ["processId"] = 50 }), ["truncated"] = false, ["warnings"] = new JsonArray() });
            polls++;
            var els = new JsonArray();
            if (returnReady && polls >= 2)
                els.Add(new JsonObject { ["id"] = "e0", ["role"] = "Button", ["name"] = "Ready", ["enabled"] = true, ["path"] = new JsonArray(0), ["runtimeId"] = new JsonArray(1), ["processId"] = 50 });
            return Task.FromResult(new JsonObject { ["window"] = new JsonObject { ["title"] = "Wait" }, ["elements"] = els, ["truncated"] = false, ["warnings"] = new JsonArray() });
        });
        string wid = (await waitDesktop.HandleAsync("desktop.windows", new())).Obj("result")!["windows"]![0]!["windowId"]!.GetValue<string>();
        string earliestSnap = "";
        for (int i = 0; i < 16; i++)
        {
            string snap = (await waitDesktop.HandleAsync("desktop.find", new() { ["windowId"] = wid, ["role"] = "Button" })).Obj("result")!.Str("snapshotId")!;
            if (i == 0) earliestSnap = snap;
        }
        // Run a missed wait (~2-3 polls); zero snapshots should be registered so earliestSnap stays intact.
        var missedWait = (await waitDesktop.HandleAsync("desktop.wait", new() { ["windowId"] = wid, ["name"] = "NeverAppears", ["waitMs"] = 350 })).Obj("result")!;
        Require(missedWait.Bool("matched") == false && polls >= 2 && missedWait["snapshotId"] is null,
            "Missed wait unexpectedly matched or exposed a snapshotId.");
        var readEarliest = await waitDesktop.HandleAsync("desktop.read", new() { ["snapshotId"] = earliestSnap, ["elementIds"] = new JsonArray("e0") });
        Require(readEarliest.Bool("ok") == true, "Missed wait polls evicted an existing snapshot slot.");

        polls = 0;
        returnReady = true;
        var waited = (await waitDesktop.HandleAsync("desktop.wait", new() { ["windowId"] = wid, ["name"] = "Ready", ["waitMs"] = 3000 })).Obj("result")!;
        Require(waited.Bool("matched") == true && polls == 2 && !string.IsNullOrEmpty(waited.Str("snapshotId")) && waited["elements"]![0]!["path"] is null,
            "Fast wait did not match cleanly with stripped private references.");
        return "warm worker PID reuse, stderr drain, timeout kill/respawn, half-line & size-limit abort, and zero-miss-snapshot wait verified";
    }
}
