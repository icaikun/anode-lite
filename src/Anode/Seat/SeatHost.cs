using System.Diagnostics;
using System.Text.Json.Nodes;
using Anode.Core.Bridge;
using Anode.Core.Capture;
using Anode.Core.Input;
using Anode.Core.Processes;
using Anode.Core.Session;
using Anode.Core.Util;
using Anode.Core.Desktop;
using Anode.Core.Agents;
using Anode.Core.Display;

namespace Anode.Seat;

/// <summary>
/// The half of Anode that lives inside the seat.
///
/// It is launched once, into the child session, by the daemon. From then on it is an
/// ordinary interactive process in that session, which is precisely what makes the
/// isolation real: the programs it starts are children of a process in the seat, the
/// input it injects goes to the seat's input queue, and the screen it captures is the
/// seat's desktop. Applications can still hand work to their existing instances
/// elsewhere; process placement alone does not isolate shared application state.
///
/// It serves one named pipe and speaks the same newline-delimited JSON as everything
/// else. It dies when the seat is logged off, which is the intended way to stop it.
/// </summary>
internal static partial class SeatHost
{
    private static readonly ManualResetEventSlim Stopping = new(false);
    private static readonly Stopwatch Uptime = Stopwatch.StartNew();
    private static readonly DesktopTools Desktop = new();
    private static readonly ExecutionJobs Jobs = new();
    private static readonly SeatDisplay Display = new(AskDaemonAsync, record: Log.Info);
    private static readonly DesktopLease Lease = new(EndLease, Jobs.CancelOwned, record: Log.Info);
    private static readonly CancellationTokenSource DesktopStopping = new();

    public static int Run()
    {
        Log.SetRole("seat");
        uint session = ChildSession.CurrentSessionId();
        Log.Info($"seat host starting in session {session} (pid {System.Environment.ProcessId})");
        // Screenshots and input use the seat's physical pixels at every scale, as the desktop worker's bounds do.
        if (!SeatDisplay.UsePhysicalPixels()) Log.Warn("could not make the seat host DPI aware; above 100% scaling, screenshots and input use DPI-scaled coordinates");

        // Refuse to run in the parent session. If the Task Scheduler hand-off ever
        // misfires, injecting input here would type onto the user's screen, which is
        // the one thing this project exists to prevent.
        // WTSGetChildSessionId is relative to the caller's session. Ask the daemon
        // in the parent session to resolve it, rather than looking for a child of
        // the child session from here.
        try { VerifyCurrentSession(); }
        catch (InvalidOperationException)
        {
            Log.Error($"seat host refuses to run: the parent daemon did not identify session {session} as its child");
            Console.Error.WriteLine(
                $"anode seat host must run inside the child session. This process is in session {session}.");
            return 3;
        }

        using var server = new JsonPipeServer(Env.SeatPipe, HandleAsync);
        server.Start();
        using var expiry = new System.Threading.Timer(_ =>
        {
            try { Lease.ExpireIdle(); }
            catch (Exception ex) { Log.Error("lease cleanup failed; desktop transfer remains blocked", ex); }
        }, null, 1000, 1000);
        Log.Info($"seat host listening on \\\\.\\pipe\\{Env.SeatPipe}");

        AppDomain.CurrentDomain.ProcessExit += (_, _) => { DesktopWorker.Shutdown(); Jobs.Dispose(); };
        Stopping.Wait();

        DesktopWorker.Shutdown();
        Jobs.Dispose();
        Log.Info("seat host stopped");
        return 0;
    }

    /// <summary>The daemon's display operation: the startup display, or a change it makes through its viewer.</summary>
    private static async Task<JsonObject> AskDaemonAsync(JsonObject request, int timeoutMs, CancellationToken cancel)
    {
        using var daemon = await JsonPipeClient.TryConnectAsync(Env.ControlPipe, 2000, cancel).ConfigureAwait(false);
        return daemon is null ? JsonLine.Fail("Anode's daemon did not answer.")
            : await daemon.RequestAsync("seat.display", request, timeoutMs, cancel).ConfigureAwait(false);
    }

    internal static void VerifyCurrentSession(int timeoutMs = 5000)
    {
        var clock = Stopwatch.StartNew();
        uint session = ChildSession.CurrentSessionId();
        int connectBudget = Math.Max(200, timeoutMs);
        using var daemon = JsonPipeClient.TryConnectAsync(Env.ControlPipe, connectBudget).GetAwaiter().GetResult();
        int remaining = Math.Max(200, timeoutMs - (int)clock.ElapsedMilliseconds);
        var identity = daemon?.RequestAsync("seat.identity", timeoutMs: remaining).GetAwaiter().GetResult();
        if (!MatchesSeat(session, identity))
            throw new InvalidOperationException($"Refusing desktop access: the parent daemon did not verify session {session} as its child.");
    }

    private static void EndLease()
    {
        Desktop.InvalidateLease();
        InputInjector.ReleaseHeld();
        Display.EndLease();
    }

    internal static bool MatchesSeat(uint session, JsonObject? identity)
    {
        var result = identity?.Obj("result");
        return session is > 0 and < int.MaxValue
            && identity?.Bool("ok") == true
            && result?.Int("session") == (int)session
            && result.Int("parentSession") is int parent and > 0
            && parent != (int)session;
    }

    private static Task<JsonObject> HandleAsync(JsonObject request)
    {
        // Emergency shutdown remains independent of desktop ownership and the interaction queue.
        if (request.Str("op") == "shutdown")
        {
            DesktopStopping.Cancel(); DesktopWorker.Shutdown(); Jobs.Dispose();
            return Task.FromResult(Dispatch("shutdown", request));
        }
        return Lease.HandleAsync(request, HandleOwnedAsync, DesktopStopping.Token);
    }

    private static async Task<JsonObject> HandleOwnedAsync(JsonObject request, CancellationToken cancel)
    {
        string op = request.Str("op") ?? string.Empty;
        // The display a previous lease changed is put back before the next owner looks or acts, in the action's time.
        if (AgentAccess.RequiresLease(op) && await Display.RestoredAsync(cancel, request).ConfigureAwait(false) is { } restoring) return restoring;
        if (op == "display.set") return await ChangeDisplayAsync(request, cancel).ConfigureAwait(false);
        if (op is "exec.start" or "exec.read")
        {
            var args = AgentAccess.Arguments(request);
            string owner = request.Str("agentId")!;
            if (op == "exec.read") return JsonLine.Ok(await Jobs.ReadAsync(args, owner, cancel).ConfigureAwait(false));
            Desktop.InvalidateObservations();
            return JsonLine.Ok(await Jobs.StartAsync(args, owner, cancel).ConfigureAwait(false));
        }
        bool desktop = DesktopTools.ToolName(op) is not null;
        bool changesUi = op.StartsWith("input.", StringComparison.Ordinal) || op is "run" or "ps.kill";
        if (!desktop && !changesUi) return Dispatch(op, request, cancel);
        if (changesUi) Desktop.InvalidateObservations();
        // Typing can take most of a request's time, so it stops at the request's deadline, or at a shutdown sent on
        // another connection. The daemon's own shutdown waits behind it; the sign-out that follows ends it.
        if (op == "input.text")
            return InputInjector.TypeText(request.Str("text") ?? throw new ArgumentException("text needs 'text'."),
                request.Int("perCharMs"), request.Int("timeoutMs") ?? 60_000, cancel);
        if (op == "input.sequence")
            return ExecuteSequence(request, cancel);
        if (op == "input.act")
            return await ExecuteActAsync(request, cancel).ConfigureAwait(false);
        return desktop ? await Desktop.HandleAsync(op, request, cancel).ConfigureAwait(false) : Dispatch(op, request, cancel);
    }

    private static async Task<JsonObject> ChangeDisplayAsync(JsonObject request, CancellationToken cancel)
    {
        var args = AgentAccess.Arguments(request);
        // Every window and control may move or resize; window IDs stay valid.
        Desktop.InvalidateObservations();
        var reply = await Display.SetAsync(args, cancel).ConfigureAwait(false);
        if (reply.Bool("ok") != true || args.Bool("screenshot") != true || reply.Obj("result") is not { } result) return reply;
        // Apps redraw and Explorer lays the taskbar out again after a display change.
        await Task.Delay(750, cancel).ConfigureAwait(false);
        try
        {
            var shot = ScreenCapture.Capture(args.Int("maxWidth") ?? 1280, "png");
            result["screenshot"] = new JsonObject
            {
                ["data"] = Convert.ToBase64String(shot.Bytes), ["mimeType"] = shot.MimeType,
                ["width"] = shot.Width, ["height"] = shot.Height, ["sourceWidth"] = shot.SourceWidth, ["sourceHeight"] = shot.SourceHeight
            };
        }
        catch (Exception ex)
        {
            result["screenshotError"] = "Seat capture unavailable: " + ex.Message + " The display change stands; use seat_observe for accessible controls.";
        }
        return reply;
    }

    /// <param name="cancel">Ends input holds and screen waits at the request's deadline.</param>
    private static JsonObject Dispatch(string op, JsonObject r, CancellationToken cancel = default)
    {
        switch (op)
        {
            case "ping":
            {
                var display = SeatDisplay.Measure();
                var cursor = InputInjector.CursorPosition();
                return JsonLine.Ok(new JsonObject
                {
                    ["session"] = ChildSession.CurrentSessionId(),
                    ["pid"] = System.Environment.ProcessId,
                    ["user"] = System.Environment.UserName,
                    ["uptimeSeconds"] = Math.Round(Uptime.Elapsed.TotalSeconds, 1),
                    ["screen"] = display.ToJson(),
                    ["cursor"] = new JsonObject { ["x"] = cursor.X, ["y"] = cursor.Y }
                });
            }

            case "screenshot":
            {
                var bounds = ScreenCapture.SeatBounds();
                Rectangle? region = null;
                if (r.Int("x") is int rx && r.Int("y") is int ry && r.Int("width") is int rw && r.Int("height") is int rh)
                {
                    var requested = new Rectangle(rx, ry, rw, rh);
                    var clamped = Rectangle.Intersect(bounds, requested);
                    if (clamped.Width <= 0 || clamped.Height <= 0)
                        return JsonLine.Fail($"Requested screenshot region ({rx},{ry},{rw}x{rh}) lies outside seat bounds ({bounds.Width}x{bounds.Height}).");
                    region = clamped;
                }
                string frameId = WindowAccess.LayoutFingerprint(bounds.Size);
                var shot = ScreenCapture.Capture(
                    maxWidth: r.Int("maxWidth"),
                    format: r.Str("format") ?? "png",
                    jpegQuality: r.Int("quality") ?? 80,
                    region: region);

                var payload = new JsonObject
                {
                    ["mimeType"] = shot.MimeType,
                    ["width"] = shot.Width,
                    ["height"] = shot.Height,
                    ["sourceWidth"] = shot.SourceWidth,
                    ["sourceHeight"] = shot.SourceHeight,
                    ["screenWidth"] = bounds.Width,
                    ["screenHeight"] = bounds.Height,
                    ["frameId"] = frameId,
                    ["bytes"] = shot.Bytes.Length,
                    ["data"] = Convert.ToBase64String(shot.Bytes)
                };
                if (region is Rectangle cropped)
                    payload["region"] = WindowAccess.RectangleJson(cropped);
                return JsonLine.Ok(payload);
            }

            case "input.move":
            {
                int? dx = r.Int("dx");
                int? dy = r.Int("dy");
                if (dx.HasValue || dy.HasValue)
                {
                    // Relative motion, which is what games reading raw input expect.
                    InputInjector.MoveBy(dx ?? 0, dy ?? 0);
                }
                else
                {
                    int x = r.Int("x") ?? throw new ArgumentException("move needs x and y, or dx and dy.");
                    int y = r.Int("y") ?? throw new ArgumentException("move needs x and y, or dx and dy.");
                    InputInjector.MoveTo(x, y);
                }
                var at = InputInjector.CursorPosition();
                return JsonLine.Ok(new JsonObject { ["x"] = at.X, ["y"] = at.Y });
            }

            case "input.click":
            {
                if (r.Str("frameId") is { } expectedFrame)
                {
                    string currentFrame = WindowAccess.LayoutFingerprint(ScreenCapture.SeatBounds().Size);
                    if (!string.Equals(currentFrame, expectedFrame, StringComparison.Ordinal))
                    {
                        var stale = JsonLine.Fail(
                            $"The desktop window layout changed since screenshot frame '{expectedFrame}' (now '{currentFrame}'). Take a fresh screenshot or observe before clicking.");
                        stale["errorCode"] = "gui_frame_stale";
                        return stale;
                    }
                }
                InputInjector.Click(
                    r.Str("button") ?? "left",
                    r.Int("x"), r.Int("y"),
                    r.Int("count") ?? 1,
                    r.Int("holdMs") ?? 20);
                return JsonLine.Ok();
            }

            case "input.down":
                InputInjector.MouseDown(r.Str("button") ?? "left", r.Int("x"), r.Int("y"));
                return JsonLine.Ok();

            case "input.up":
                InputInjector.MouseUp(r.Str("button") ?? "left", r.Int("x"), r.Int("y"));
                return JsonLine.Ok();

            case "input.drag":
                InputInjector.Drag(
                    r.Int("fromX") ?? throw new ArgumentException("drag needs fromX."),
                    r.Int("fromY") ?? throw new ArgumentException("drag needs fromY."),
                    r.Int("toX") ?? throw new ArgumentException("drag needs toX."),
                    r.Int("toY") ?? throw new ArgumentException("drag needs toY."),
                    r.Str("button") ?? "left",
                    r.Int("steps") ?? 24,
                    r.Int("stepMs") ?? 8);
                return JsonLine.Ok();

            case "input.scroll":
            {
                int amount = r.Int("amount") ?? -3;
                bool horizontal = r.Bool("horizontal") ?? false;
                long notches = Math.Abs((long)amount);
                string direction = horizontal ? (amount < 0 ? "left" : "right") : (amount < 0 ? "down" : "up");
                return JsonLine.Ok(ScreenSettle.Real(() => InputInjector.Scroll(amount, horizontal),
                    $"Scrolled {notches} {(notches == 1 ? "notch" : "notches")} {direction}", r.Int("timeoutMs") ?? 60_000, cancel));
            }

            case "input.key":
            {
                string keys = r.Str("keys") ?? throw new ArgumentException("key needs 'keys', for example \"ctrl+s\".");
                void Press() => InputInjector.Press(keys, r.Int("holdMs") ?? 40, r.Bool("scanCode") ?? true, cancel);
                if (ScreenSettle.IsScrollingKey(keys))
                    return JsonLine.Ok(ScreenSettle.Real(Press, $"Pressed {keys}", r.Int("timeoutMs") ?? 60_000, cancel));
                Press();
                return JsonLine.Ok();
            }

            case "input.keydown":
                InputInjector.KeyDown(r.Str("key") ?? throw new ArgumentException("keydown needs 'key'."),
                    r.Bool("scanCode") ?? true);
                return JsonLine.Ok();

            case "input.keyup":
                InputInjector.KeyUp(r.Str("key") ?? throw new ArgumentException("keyup needs 'key'."),
                    r.Bool("scanCode") ?? true);
                return JsonLine.Ok();

            case "run":
                return RunProgram(r, ChildSession.CurrentSessionId(), cancel: cancel);

            case "ps.list":
                return JsonLine.Ok(new JsonObject
                {
                    ["session"] = ChildSession.CurrentSessionId(),
                    ["processes"] = ProcessControl.List(ChildSession.CurrentSessionId(), r.Bool("windowedOnly") ?? true)
                });

            case "ps.kill":
            {
                uint session = ChildSession.CurrentSessionId();
                if (r.Int("pid") is int pid)
                {
                    ProcessControl.Kill(pid, session);
                    return JsonLine.Ok(new JsonObject { ["killed"] = pid });
                }
                string name = r.Str("name") ?? throw new ArgumentException("ps.kill needs 'pid' or 'name'.");
                int count = ProcessControl.KillByName(name, session);
                return JsonLine.Ok(new JsonObject { ["killed"] = count, ["name"] = name });
            }

            case "shutdown":
                Log.Info("seat host asked to stop");
                Task.Run(async () => { await Task.Delay(200); Stopping.Set(); });
                return JsonLine.Ok();

            default:
                return JsonLine.Fail($"Unknown seat operation '{op}'.");
        }
    }

    /// <summary>How long <c>run</c> waits for Windows to start a program before it answers that the start is pending.</summary>
    internal static readonly TimeSpan LaunchWait = TimeSpan.FromSeconds(10);

    /// <param name="wait">How long to wait for the start; <see cref="LaunchWait"/> unless a check passes less.</param>
    /// <param name="cancel">The request's deadline; the reply then says the start is still pending.</param>
    internal static JsonObject RunProgram(JsonObject request, uint session,
        Func<ProcessStartInfo, Process?>? launch = null,
        TimeSpan? wait = null, CancellationToken cancel = default)
    {
        string path = request.Str("path") ?? throw new ArgumentException("run needs 'path'.");

        var info = new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = true,
            WorkingDirectory = request.Str("cwd") ?? SafeWorkingDirectory(path)
        };
        if (request["args"] is JsonArray args)
            foreach (var argument in args)
                if (argument is not null) info.ArgumentList.Add(argument.ToString());

        var waited = Stopwatch.StartNew();
        // A seat reports ready once its host answers, which can be before Explorer has finished building the desktop.
        // Packaged apps (Calculator, Settings) launched in that window can stay on their splash screen, so the first
        // launch waits for the shell; later launches pay nothing. An injected launcher (tests) skips the real desktop.
        if (launch is null)
        {
            if (!WaitForShellOnce(cancel))
                return JsonLine.Fail($"The request ended while the seat's desktop was still starting; {path} was not started.");
            // Packaged apps start through a shell broker; without a foreground grant they can stay on their splash window
            // in a seat that has no foreground window yet. The grant only affects this seat's session.
            if (!Core.Native.Native.AllowSetForegroundWindow(Core.Native.Native.ASFW_ANY))
                Log.Info("seat foreground grant before launch was refused");
        }
        // Nothing starts once the request has ended; a start already handed to Windows cannot be taken back.
        if (cancel.IsCancellationRequested)
            return JsonLine.Fail($"The request ended before {path} was started; it was not started.");
        var start = StartOffThread(launch ?? Process.Start, info, cancel);
        bool finished;
        try { finished = start.Wait(wait ?? LaunchWait, cancel); }
        catch (OperationCanceledException) { finished = false; }
        catch (AggregateException) { finished = true; }
        if (start.IsCanceled) return JsonLine.Fail($"The request ended before {path} was started; it was not started.");
        if (finished)
        {
            // A failed start reaches the caller as its own exception, as it did when the start ran on this thread.
            int? pid = start.GetAwaiter().GetResult();
            Log.Info($"seat launched: {path}");
            return JsonLine.Ok(new JsonObject { ["pid"] = pid, ["path"] = path, ["session"] = session, ["agentId"] = request.Str("agentId") });
        }

        _ = start.ContinueWith(done => Log.Info(done.IsCanceled
            ? $"seat launch of {path} was not started: the request ended first"
            : done.IsFaulted
            ? $"seat launch of {path} failed after it was answered: {done.Exception!.InnerException!.Message}"
            : $"seat launched after a wait: {path} (pid {done.Result?.ToString() ?? "none"})"), TaskScheduler.Default);
        Log.Info($"seat launch pending: {path}");
        return JsonLine.Ok(new JsonObject
        {
            ["pid"] = null, ["path"] = path, ["session"] = session, ["agentId"] = request.Str("agentId"), ["pending"] = true,
            ["summary"] = $"Windows has not finished starting {path} after {Math.Max(1, (int)Math.Round(waited.Elapsed.TotalSeconds))} s. It may be waiting "
                + "on a prompt in the seat, such as \"Open File - Security Warning\" for a downloaded file. The seat stays usable: look with "
                + "seat_screenshot or seat_windows and answer the prompt with seat_click or seat_key; the program starts once it is answered. "
                + "Don't run it again, or a second copy starts after the first."
        });
    }

    /// <summary>
    /// Starts a program on a thread of its own. Windows shows a prompt such as "Open File - Security Warning" for a
    /// downloaded file on the thread that asks it to open the file, and waits there until someone answers. On the
    /// host's request thread that froze every later desktop request until the host was killed (B-059).
    /// </summary>
    private static Task<int?> StartOffThread(Func<ProcessStartInfo, Process?> launch, ProcessStartInfo info, CancellationToken cancel = default)
    {
        var done = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                if (cancel.IsCancellationRequested) { done.TrySetCanceled(cancel); return; }
                using var started = launch(info);
                done.TrySetResult(started?.Id);
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
        }) { IsBackground = true, Name = "seat launch" };
        // The shell's own start path runs in a single-threaded apartment.
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private static string SafeWorkingDirectory(string path)
    {
        try
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
            return Directory.Exists(directory) ? directory! : System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        }
        catch
        {
            return System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        }
    }

    private static JsonObject ExecuteSequence(JsonObject r, CancellationToken cancel)
    {
        var args = AgentAccess.Arguments(r);
        if (Mcp.Tools.ValidateArguments("seat_sequence", args) is { } invalid)
            return JsonLine.Fail(invalid);

        if (args.Str("frameId") is { } expectedFrame)
        {
            string currentFrame = WindowAccess.LayoutFingerprint(ScreenCapture.SeatBounds().Size);
            if (!string.Equals(currentFrame, expectedFrame, StringComparison.Ordinal))
            {
                var stale = JsonLine.Fail(
                    $"The desktop window layout changed since screenshot frame '{expectedFrame}' (now '{currentFrame}'). Take a fresh screenshot or observe before running seat_sequence.");
                stale["errorCode"] = "gui_frame_stale";
                return stale;
            }
        }

        var steps = args["steps"]!.AsArray();
        bool stopOnWindowChange = args.Bool("stopOnWindowChange") ?? true;
        int requestTimeout = r.Int("timeoutMs") ?? 60_000;
        int requestedBudget = args.Int("budgetMs") ?? 15_000;
        int budgetMs = Math.Min(requestedBudget, Math.Max(1000, requestTimeout - 2000));
        if (budgetMs < requestedBudget)
        {
            var shrunk = (JsonObject)args.DeepClone();
            shrunk["budgetMs"] = budgetMs;
            if (Mcp.Tools.ValidateArguments("seat_sequence", shrunk) is { } shrunkInvalid)
                return JsonLine.Fail(shrunkInvalid);
        }
        bool screenshotAfter = args.Bool("screenshotAfter") ?? true;
        string format = args.Str("format") ?? "jpeg";
        int maxWidth = args.Int("maxWidth") ?? 1280;
        int quality = args.Int("quality") ?? 80;

        IntPtr initialFg = WindowAccess.ForegroundRoot();
        if (stopOnWindowChange && initialFg == IntPtr.Zero)
        {
            var noFg = JsonLine.Fail("No foreground window is available to guard. Focus the target window first, or set stopOnWindowChange=false.");
            noFg["errorCode"] = "no_foreground_window";
            return noFg;
        }

        (string Reason, string Detail)? CheckGuard()
        {
            if (!stopOnWindowChange) return null;
            if (WindowAccess.HasOwnedModalDialog(initialFg))
                return ("modal_opened", "A modal dialog blocked the active window.");
            IntPtr fgNow = WindowAccess.ForegroundRoot();
            if (fgNow == IntPtr.Zero)
                return ("window_changed", "Foreground window became unavailable during sequence.");
            if (fgNow != initialFg)
                return ("window_changed", "Foreground window changed during sequence.");
            return null;
        }

        using var seqCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        seqCts.CancelAfter(budgetMs);
        var seqToken = seqCts.Token;

        var watch = Stopwatch.StartNew();
        var trace = new JsonArray();
        int completed = 0;
        int? stoppedAt = null;
        string? stoppedReason = null;
        string? stoppedDetail = null;

        for (int i = 0; i < steps.Count; i++)
        {
            if (cancel.IsCancellationRequested)
            {
                stoppedAt = i; stoppedReason = "cancelled"; stoppedDetail = "Sequence was cancelled.";
                break;
            }
            if (seqToken.IsCancellationRequested || watch.ElapsedMilliseconds >= budgetMs)
            {
                stoppedAt = i; stoppedReason = "budget_exceeded"; stoppedDetail = $"Sequence exceeded its {budgetMs} ms budget.";
                break;
            }
            if (i > 0 && CheckGuard() is { } tripped)
            {
                stoppedAt = i; stoppedReason = tripped.Reason; stoppedDetail = tripped.Detail;
                break;
            }

            var step = steps[i]!.AsObject();
            string action = step.Str("action")!;
            var stepWatch = Stopwatch.StartNew();
            try
            {
                switch (action)
                {
                    case "click":
                    {
                        string? clickGuardReason = null;
                        string? clickGuardDetail = null;
                        try
                        {
                            InputInjector.Click(
                                step.Str("button") ?? "left",
                                step.Int("x"), step.Int("y"),
                                step.Int("count") ?? 1,
                                step.Int("holdMs") ?? 20,
                                seqToken,
                                () =>
                                {
                                    if (CheckGuard() is { } g)
                                    {
                                        clickGuardReason = g.Reason;
                                        clickGuardDetail = g.Detail;
                                        return g.Detail;
                                    }
                                    return null;
                                });
                        }
                        catch (TextTyping.Refused) when (clickGuardReason is not null)
                        {
                            stoppedAt = i;
                            stoppedReason = clickGuardReason;
                            stoppedDetail = clickGuardDetail ?? "Active window changed between double-click presses.";
                            trace.Add(new JsonObject
                            {
                                ["index"] = i, ["action"] = action, ["ok"] = false,
                                ["partlySent"] = true, ["error"] = stoppedDetail,
                                ["elapsedMs"] = stepWatch.ElapsedMilliseconds
                            });
                            goto Finish;
                        }
                        break;
                    }
                    case "move":
                        InputInjector.MoveTo(step.Int("x")!.Value, step.Int("y")!.Value);
                        break;
                    case "type":
                    {
                        int leftMs = Math.Max(0, budgetMs - (int)watch.ElapsedMilliseconds);
                        string? guardReason = null;
                        string? guardDetail = null;
                        var typed = InputInjector.TypeText(step.Str("text")!, step.Int("perCharMs"), leftMs, seqToken, () =>
                        {
                            if (CheckGuard() is { } g)
                            {
                                guardReason = g.Reason;
                                guardDetail = g.Detail;
                                return g.Detail;
                            }
                            return null;
                        });
                        if (typed.Bool("ok") != true)
                        {
                            stoppedAt = i;
                            stoppedReason = guardReason ?? (cancel.IsCancellationRequested ? "cancelled" : seqToken.IsCancellationRequested ? "budget_exceeded" : "typing_failed");
                            stoppedDetail = guardDetail ?? typed.Str("error") ?? "Typing did not complete.";
                            var typeResult = typed.Obj("result");
                            var stepEntry = new JsonObject
                            {
                                ["index"] = i, ["action"] = action, ["ok"] = false,
                                ["error"] = stoppedDetail,
                                ["elapsedMs"] = stepWatch.ElapsedMilliseconds
                            };
                            foreach (string k in new[] { "typed", "total", "nextIndex", "partlySent" })
                            {
                                if (typeResult?[k] is { } v) stepEntry[k] = v.DeepClone();
                                else if (typed[k] is { } vTop) stepEntry[k] = vTop.DeepClone();
                            }
                            trace.Add(stepEntry);
                            goto Finish;
                        }
                        break;
                    }
                    case "key":
                        InputInjector.Press(step.Str("keys")!, step.Int("holdMs") ?? 40, useScanCode: true, seqToken);
                        break;
                    case "scroll":
                        InputInjector.Scroll(step.Int("amount") ?? -3, step.Bool("horizontal") ?? false);
                        break;
                    case "wait":
                    {
                        int requestedMs = step.Int("ms")!.Value;
                        int leftMs = Math.Max(0, budgetMs - (int)watch.ElapsedMilliseconds);
                        if (requestedMs > leftMs)
                        {
                            stoppedAt = i;
                            stoppedReason = "budget_exceeded";
                            stoppedDetail = $"Wait step {i} ({requestedMs} ms) exceeds remaining sequence budget ({leftMs} ms).";
                            goto Finish;
                        }
                        if (requestedMs > 0 && InputInjector.Hold(requestedMs, seqToken))
                        {
                            stoppedAt = i;
                            stoppedReason = cancel.IsCancellationRequested ? "cancelled" : "budget_exceeded";
                            stoppedDetail = cancel.IsCancellationRequested ? "Sequence wait was cancelled." : $"Sequence exceeded its {budgetMs} ms budget during wait.";
                            goto Finish;
                        }
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                stoppedAt = i;
                stoppedReason = cancel.IsCancellationRequested ? "cancelled" : "budget_exceeded";
                stoppedDetail = cancel.IsCancellationRequested
                    ? $"Step {i} ({action}) was cancelled."
                    : $"Step {i} ({action}) exceeded the {budgetMs} ms sequence budget.";
                break;
            }
            catch (Exception ex)
            {
                stoppedAt = i; stoppedReason = "step_failed"; stoppedDetail = ex.Message;
                trace.Add(new JsonObject { ["index"] = i, ["action"] = action, ["ok"] = false, ["error"] = ex.Message, ["elapsedMs"] = stepWatch.ElapsedMilliseconds });
                break;
            }

            completed++;
            trace.Add(new JsonObject { ["index"] = i, ["action"] = action, ["ok"] = true, ["elapsedMs"] = stepWatch.ElapsedMilliseconds });

            if (i + 1 < steps.Count)
            {
                int pause = step.Int("afterMs") ?? (action == "wait" ? 0 : 40);
                int leftMs = Math.Max(0, budgetMs - (int)watch.ElapsedMilliseconds);
                if (pause > leftMs)
                {
                    stoppedAt = i + 1; stoppedReason = "budget_exceeded"; stoppedDetail = $"Sequence exceeded its {budgetMs} ms budget before step {i + 1}.";
                    break;
                }
                if (pause > 0 && InputInjector.Hold(pause, seqToken))
                {
                    stoppedAt = i + 1;
                    stoppedReason = cancel.IsCancellationRequested ? "cancelled" : "budget_exceeded";
                    stoppedDetail = cancel.IsCancellationRequested ? "Sequence cancelled between steps." : $"Sequence exceeded its {budgetMs} ms budget before step {i + 1}.";
                    break;
                }
            }
        }

    Finish:
        var bounds = ScreenCapture.SeatBounds();
        string nextFrame = WindowAccess.LayoutFingerprint(bounds.Size);
        var payload = new JsonObject
        {
            ["ok"] = stoppedReason is null,
            ["completed"] = completed,
            ["total"] = steps.Count,
            ["remaining"] = steps.Count - completed,
            ["elapsedMs"] = watch.ElapsedMilliseconds,
            ["frameId"] = nextFrame,
            ["steps"] = trace
        };
        if (stoppedAt is int stopIdx) payload["stoppedAt"] = stopIdx;
        if (stoppedReason is not null) payload["reason"] = stoppedReason;

        string captureLine = "";
        if (screenshotAfter)
        {
            try
            {
                var shot = ScreenCapture.Capture(maxWidth, format, quality);
                payload["screenshot"] = new JsonObject
                {
                    ["data"] = Convert.ToBase64String(shot.Bytes),
                    ["mimeType"] = shot.MimeType,
                    ["width"] = shot.Width,
                    ["height"] = shot.Height,
                    ["sourceWidth"] = shot.SourceWidth,
                    ["sourceHeight"] = shot.SourceHeight
                };
                captureLine = $" Screenshot {shot.Width}x{shot.Height} (captured at {shot.SourceWidth}x{shot.SourceHeight}).";
            }
            catch (Exception ex)
            {
                payload["screenshotError"] = "Seat capture unavailable: " + ex.Message;
                captureLine = $" Capture unavailable: {ex.Message}";
            }
        }

        string summary = stoppedReason is null
            ? $"Sequence completed {completed}/{steps.Count} step(s) in {watch.ElapsedMilliseconds} ms. Frame {nextFrame}.{captureLine}"
            : $"Sequence stopped at step {stoppedAt} ({stoppedReason}): {stoppedDetail} Completed {completed}/{steps.Count}. Frame {nextFrame}.{captureLine}";
        payload["summary"] = summary;

        if (stoppedReason is not null)
        {
            var failed = JsonLine.Fail(summary);
            failed["errorCode"] = stoppedReason;
            failed["result"] = payload;
            return failed;
        }
        return JsonLine.Ok(payload);
    }
}
