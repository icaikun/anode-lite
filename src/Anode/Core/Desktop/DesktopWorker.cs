using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Anode.Core.Bridge;
using Anode.Core.Processes;
using Anode.Core.Util;

namespace Anode.Core.Desktop;

internal static class DesktopWorker
{
    internal const int MaxRequestChars = 524_288;
    internal const int MaxResponseChars = 4_000_000;

    private static readonly DesktopWorkerClient SharedClient = new();

    public static int Run(string[]? args = null)
    {
        args ??= Array.Empty<string>();
        bool persistent = args.Any(a => a.Equals("--persistent", StringComparison.OrdinalIgnoreCase));
        bool selftestLoop = args.Any(a => a.Equals("--selftest-loop", StringComparison.OrdinalIgnoreCase));
        if (selftestLoop) return RunSelftestLoop();

        // Window and control bounds in the seat's physical pixels, the space its screenshots and input use at every scale.
        Display.SeatDisplay.UsePhysicalPixels();
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        if (persistent) return RunPersistentLoop(output);

        try
        {
            Seat.SeatHost.VerifyCurrentSession();
            using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
            string line = input.ReadLine() ?? throw new ArgumentException("Missing worker request.");
            if (line.Length > MaxRequestChars) throw new ArgumentException("Worker request is too large.");
            var request = JsonLine.Parse(line) ?? throw new ArgumentException("Invalid worker request.");
            // UI Automation must not run on the WinForms STA entry thread.
            var result = RunOnMtaThread(() => Execute(request));
            output.WriteLine(JsonLine.Ok(result).ToJsonString());
            return 0;
        }
        catch (Exception ex)
        {
            output.WriteLine(JsonLine.Fail(ex.Message).ToJsonString());
            return 1;
        }
    }

    private static int RunPersistentLoop(StreamWriter output)
    {
        try
        {
            Seat.SeatHost.VerifyCurrentSession(3000);
        }
        catch (Exception ex)
        {
            output.WriteLine(JsonLine.Fail(ex.Message).ToJsonString());
            return 1;
        }

        using var mta = new DedicatedMtaExecutor();
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        try
        {
            while (true)
            {
                string? line = input.ReadLine();
                if (line is null) return 0;
                if (line.Length == 0) continue;

                long reqId = 0;
                JsonObject response;
                try
                {
                    if (line.Length > MaxRequestChars + 128)
                        throw new ArgumentException("Worker request is too large.");
                    var envelope = JsonLine.Parse(line) ?? throw new ArgumentException("Invalid worker request.");
                    reqId = envelope["reqId"]?.GetValue<long>() ?? 0;
                    var request = envelope.Obj("request") ?? throw new ArgumentException("Missing worker request payload.");
                    if (request.Str("op") == "__quit")
                    {
                        var bye = JsonLine.Ok(new JsonObject { ["exiting"] = true });
                        bye["reqId"] = reqId;
                        output.WriteLine(bye.ToJsonString());
                        return 0;
                    }

                    // Re-verify child-session binding on every request within a bounded handshake budget.
                    // Per-character focus checks inside a freshly verified watch reuse that start's handshake.
                    bool fastWatchCheck = request.Str("op") == "act_focus_watch"
                        && request.Str("phase") == "check"
                        && AccessibilityReader.HasFreshFocusWatch(request["watchId"]?.GetValue<long>() ?? 0);
                    if (!fastWatchCheck) Seat.SeatHost.VerifyCurrentSession(2500);
                    var result = mta.Invoke(() => Execute(request));
                    response = JsonLine.Ok(result);
                }
                catch (Exception ex)
                {
                    response = JsonLine.Fail(ex.Message);
                }
                response["reqId"] = reqId;
                output.WriteLine(response.ToJsonString());
            }
        }
        finally
        {
            try { mta.Invoke(() => { AccessibilityReader.ClearFocusWatch(); return new JsonObject(); }); } catch { }
        }
    }

    /// <summary>
    /// Internal test-only echo loop (never touches desktop or UIA) used by selftest to verify
    /// warm PID reuse, generation-bound timeout kill, oversized response abort and stderr draining.
    /// </summary>
    private static int RunSelftestLoop()
    {
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        int seq = 0;
        while (true)
        {
            string? line = input.ReadLine();
            if (line is null) return 0;
            if (line.Length == 0) continue;
            var envelope = JsonLine.Parse(line) ?? new JsonObject();
            long reqId = envelope["reqId"]?.GetValue<long>() ?? 0;
            var req = envelope.Obj("request") ?? new JsonObject();
            if (req.Str("op") == "__quit") return 0;
            if (req.Int("stderrFloodLines") is int flood && flood > 0)
            {
                for (int i = 0; i < flood; i++) Console.Error.WriteLine($"selftest-stderr-{i}-" + new string('x', 120));
                Console.Error.Flush();
            }
            if (req.Int("delayMs") is int delay && delay > 0) Thread.Sleep(delay);
            if (req.Bool("halfLineExit") == true)
            {
                output.Write("{\"ok\":true,\"partial\":");
                output.Flush();
                return 0;
            }
            if (req.Int("oversizeChars") is int oversize && oversize > 0)
            {
                output.Write("{\"reqId\":");
                output.Write(reqId);
                output.Write(",\"ok\":true,\"result\":{\"blob\":\"");
                string chunk = new string('a', 8192);
                int remaining = oversize;
                while (remaining > 0)
                {
                    int n = Math.Min(remaining, chunk.Length);
                    output.Write(n == chunk.Length ? chunk : chunk[..n]);
                    remaining -= n;
                }
                output.WriteLine("\"}}");
                continue;
            }
            seq++;
            var body = new JsonObject
            {
                ["pid"] = System.Environment.ProcessId,
                ["seq"] = seq,
                ["op"] = req.Str("op") ?? ""
            };
            if (req.Str("op") == "act_focus_watch")
            {
                body["ok"] = true;
                body["focused"] = true;
                if (req.Str("phase") == "start") body["watchId"] = req["watchId"]?.GetValue<long>() ?? 77L;
            }
            var res = JsonLine.Ok(body);
            res["reqId"] = reqId;
            output.WriteLine(res.ToJsonString());
        }
    }

    private static T RunOnMtaThread<T>(Func<T> action)
    {
        T? value = default;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { value = action(); }
            catch (Exception ex) { failure = ex; }
        })
        {
            IsBackground = true,
            Name = "AnodeDesktopUiaOneShot"
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return value!;
    }

    internal static JsonObject Execute(JsonObject request)
    {
        string op = request.Str("op") ?? "";
        JsonObject result;
        if (op == "act_focus_watch") result = AccessibilityReader.FocusWatch(request);
        else
        {
            // Any unrelated worker call drops a leftover focus watch so handlers can never leak across steps.
            AccessibilityReader.ClearFocusWatch();
            if (op == "windows") result = new JsonObject { ["windows"] = WindowAccess.List() };
            else if (op == "capabilities") result = SeatCapabilities.Read(request.Bool("probeCapture") ?? true);
            else
            {
                var target = WindowTarget.FromJson(request.Obj("target") ?? throw new ArgumentException("Missing worker target."));
                result = op switch
                {
                    "observe" => AccessibilityReader.Observe(target, request),
                    "find" => AccessibilityReader.Find(target, request),
                    "read" => AccessibilityReader.Read(target, request["elements"]?.AsArray() ?? throw new ArgumentException("Missing elements."), request),
                    "fill" => AccessibilityReader.Fill(target, request["items"]?.AsArray() ?? throw new ArgumentException("Missing items."), request),
                    "element" => AccessibilityReader.Act(target, request.Obj("element") ?? throw new ArgumentException("Missing element."), request),
                    "window" => WindowAccess.Act(target, request.Str("action") ?? "", request),
                    "act_uia" => AccessibilityReader.ActStep(target, request),
                    "act_wait_control" => AccessibilityReader.WaitControl(target, request),
                    _ => throw new ArgumentException("Unknown desktop worker operation.")
                };
            }
        }
        if (AccessibilityReader.ConsumeWorkerDirty()) result["_recycleWorker"] = true;
        return result;
    }

    public static Task<JsonObject> CallAsync(JsonObject request, CancellationToken cancel)
    {
        // Window actions call AttachThreadInput; keep them on a disposable one-shot worker so
        // an incomplete detach can never contaminate a reused worker thread's input queue.
        if (request.Str("op") == "window")
            return CallOneShotAsync(request, cancel);
        return SharedClient.CallAsync(request, cancel);
    }

    public static void Shutdown() => SharedClient.Shutdown();

    internal static TimeSpan TimeoutFor(JsonObject request)
    {
        if (request.Str("op") is "act_uia" or "act_wait_control" or "act_focus_watch")
            return TimeSpan.FromMilliseconds(Math.Clamp(request.Int("actTimeoutMs") ?? 10_000, 200, 30_000));
        int timeoutMs = request.Str("op") == "fill"
            ? Math.Clamp(request.Int("budgetMs") is int b ? b + 3000 : (request["items"] as JsonArray)?.Count * 2500 ?? 10_000, 10_000, 32_000)
            : 10_000;
        return TimeSpan.FromMilliseconds(timeoutMs);
    }

    internal static string TimeoutMessage(string? op, TimeSpan timeout)
    {
        int seconds = Math.Max(1, (int)Math.Round(timeout.TotalSeconds));
        return op is "element" or "window" or "fill" or "act_uia"
            ? $"The app did not finish the action within {seconds} seconds. Earlier or current actions may already have taken effect. Inspect again; do not replay it."
            : $"The app's accessibility provider did not respond within {seconds} seconds. The seat remains available; inspect another window or try a smaller tree.";
    }

    private static async Task<JsonObject> CallOneShotAsync(JsonObject request, CancellationToken cancel)
    {
        var info = new ProcessStartInfo(Env.ExecutablePath)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        info.ArgumentList.Add("__desktop-worker");
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the seat inspection worker.");
        return await ExchangeAsync(process, request, TimeoutFor(request), cancel).ConfigureAwait(false);
    }

    internal static async Task<JsonObject> ExchangeAsync(Process process, JsonObject request, TimeSpan timeout, CancellationToken cancel)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(timeout);
        using var killReg = deadline.Token.Register(() => TryKillProcess(process));
        var stderrDrain = DrainStderrAsync(process.StandardError);
        try
        {
            // Never log requests: value actions can contain document or form contents.
            await process.StandardInput.WriteLineAsync(request.ToJsonString()).WaitAsync(deadline.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            string result = await ReadLineBoundedAsync(process.StandardOutput, MaxResponseChars).WaitAsync(deadline.Token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The seat worker returned no valid result.");
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return ParseResult(result, expectedReqId: null);
        }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            TryKillProcess(process);
            if (cancel.IsCancellationRequested) throw new OperationCanceledException(cancel);
            throw new TimeoutException(TimeoutMessage(request.Str("op"), timeout));
        }
        finally
        {
            TryKillProcess(process);
            try { await stderrDrain.WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false); } catch { }
        }
    }

    internal static async Task<string?> ReadLineBoundedAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        bool sawAny = false;
        while (true)
        {
            int ch = await Task.Run(() =>
            {
                // Read character-by-character only at the line boundary? No: read into buffer without
                // consuming past '\n' is impossible on StreamReader.Read; use Read() into small line loop?
                // Wait: on a single-request-at-a-time protocol, nothing follows '\n' until we write the next request!
                return reader.Read(buffer, 0, buffer.Length);
            }).ConfigureAwait(false);
            if (ch == 0)
            {
                if (!sawAny) return null;
                return sb.ToString();
            }
            sawAny = true;
            for (int i = 0; i < ch; i++)
            {
                char c = buffer[i];
                if (c == '\n')
                {
                    if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                    return sb.ToString();
                }
                sb.Append(c);
                if (sb.Length > maxChars)
                    throw new InvalidOperationException("The accessibility result exceeded its size limit.");
            }
        }
    }

    internal static Task DrainStderrAsync(StreamReader stderr) => Task.Run(() =>
    {
        try
        {
            var buf = new char[1024];
            while (stderr.Read(buf, 0, buf.Length) > 0) { }
        }
        catch { }
    });

    internal static void TryKillProcess(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
    }

    internal static JsonObject ParseResult(string json, long? expectedReqId = null)
    {
        var envelope = JsonLine.Parse(json) ?? throw new InvalidOperationException("The seat worker returned no valid result.");
        if (envelope.Bool("ok") == false && envelope["reqId"] is null)
            throw new InvalidOperationException(envelope.Str("error") ?? "Seat inspection failed.");
        if (expectedReqId is long wanted && envelope["reqId"]?.GetValue<long>() != wanted)
            throw new InvalidOperationException("The seat worker reply did not match the request identity.");
        if (envelope.Bool("ok") != true) throw new InvalidOperationException(envelope.Str("error") ?? "Seat inspection failed.");
        return envelope.Obj("result")?.DeepClone().AsObject() ?? new JsonObject();
    }

    /// <summary>Dedicated single windowless MTA thread so every UIA call shares the same COM apartment.</summary>
    private sealed class DedicatedMtaExecutor : IDisposable
    {
        private readonly BlockingCollection<(Func<JsonObject> Work, TaskCompletionSource<JsonObject> Done)> _queue = new(1);
        private readonly Thread _thread;

        public DedicatedMtaExecutor()
        {
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "AnodeDesktopUiaMta"
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }

        private void Run()
        {
            foreach (var (work, done) in _queue.GetConsumingEnumerable())
            {
                try { done.SetResult(work()); }
                catch (Exception ex) { done.SetException(ex); }
            }
        }

        public JsonObject Invoke(Func<JsonObject> work)
        {
            var done = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add((work, done));
            return done.Task.GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            try { _thread.Join(1000); } catch { }
            _queue.Dispose();
        }
    }
}

/// <summary>
/// Manages one lazy, warm, single-request-at-a-time persistent desktop worker child process.
/// Timeout/cancellation/protocol faults kill only the exact generation that was active, never a
/// newly spawned replacement, and never replay an uncertain action.
/// </summary>
internal sealed class DesktopWorkerClient : IDisposable
{
    private const int DefaultMaxRequests = 200;
    private static readonly TimeSpan DefaultMaxIdle = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultMaxLifetime = TimeSpan.FromMinutes(15);
    private const long DefaultMaxPrivateBytes = 256L * 1024 * 1024;

    private sealed class WorkerInstance
    {
        public required Process Process { get; init; }
        public ExecutionJobObject? Job { get; init; }
        public required long Generation { get; init; }
        public required DateTime StartedUtc { get; init; }
        public required Task StderrDrain { get; init; }
        public int RequestCount;
        public DateTime LastUsedUtc;
        public int Killed;
        // Watch currently registered inside this worker generation; count/age rotation is deferred until stop.
        public long ActiveWatchId;
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<ProcessStartInfo> _startInfoFactory;
    private readonly int _maxRequests;
    private readonly TimeSpan _maxIdle;
    private readonly TimeSpan _maxLifetime;
    private readonly long _maxPrivateBytes;
    private readonly int _maxResponseChars;
    private readonly System.Threading.Timer _idleTimer;
    private WorkerInstance? _current;
    private long _nextGeneration;
    private long _nextReqId;
    private int _disposed;

    public DesktopWorkerClient(
        Func<ProcessStartInfo>? startInfoFactory = null,
        int maxRequests = DefaultMaxRequests,
        TimeSpan? maxIdle = null,
        TimeSpan? maxLifetime = null,
        long maxPrivateBytes = DefaultMaxPrivateBytes,
        int maxResponseChars = DesktopWorker.MaxResponseChars)
    {
        _startInfoFactory = startInfoFactory ?? DefaultPersistentStartInfo;
        _maxRequests = maxRequests;
        _maxIdle = maxIdle ?? DefaultMaxIdle;
        _maxLifetime = maxLifetime ?? DefaultMaxLifetime;
        _maxPrivateBytes = maxPrivateBytes;
        _maxResponseChars = maxResponseChars;
        _idleTimer = new System.Threading.Timer(_ => RecycleIfIdle(), null, 15_000, 15_000);
    }

    private static ProcessStartInfo DefaultPersistentStartInfo()
    {
        var info = new ProcessStartInfo(Env.ExecutablePath)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        info.ArgumentList.Add("__desktop-worker");
        info.ArgumentList.Add("--persistent");
        return info;
    }

    public Task<JsonObject> CallAsync(JsonObject request, CancellationToken cancel) =>
        CallAsync(request, DesktopWorker.TimeoutFor(request), cancel);

    public async Task<JsonObject> CallAsync(JsonObject request, TimeSpan timeout, CancellationToken cancel)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(DesktopWorkerClient));

        // Unified deadline covers queueing, worker cold start/rotation, and pipe I/O.
        // A caller timing out while waiting for _gate never touches the worker serving another call.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(timeout);

        try
        {
            await _gate.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (cancel.IsCancellationRequested) throw new OperationCanceledException(cancel);
            throw new TimeoutException(DesktopWorker.TimeoutMessage(request.Str("op"), timeout));
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(DesktopWorkerClient));

            if (deadline.IsCancellationRequested)
            {
                if (cancel.IsCancellationRequested) throw new OperationCanceledException(cancel);
                throw new TimeoutException(DesktopWorker.TimeoutMessage(request.Str("op"), timeout));
            }

            string? op = request.Str("op"), phase = request.Str("phase");
            bool isWatchStart = op == "act_focus_watch" && phase == "start";
            bool isWatchCheck = op == "act_focus_watch" && phase == "check";
            bool isWatchStop = op == "act_focus_watch" && phase == "stop";
            bool isWatchFollowup = isWatchCheck || isWatchStop;

            WorkerInstance instance;
            if (isWatchFollowup)
            {
                long reqWatchId = request["watchId"]?.GetValue<long>() ?? 0;
                // Follow-up check/stop only talks to the exact generation holding reqWatchId; never spawn a new worker.
                var existing = Volatile.Read(ref _current);
                if (reqWatchId <= 0 || existing is null || Volatile.Read(ref existing.Killed) != 0
                    || existing.ActiveWatchId != reqWatchId || IsExited(existing))
                {
                    return new JsonObject { ["ok"] = true, ["effect"] = "verified", ["focused"] = false, ["reason"] = "watch_lost" };
                }
                if (ExceedsMemoryLimit(existing))
                {
                    DiscardInstance(existing);
                    return new JsonObject { ["ok"] = true, ["effect"] = "verified", ["focused"] = false, ["reason"] = "watch_lost" };
                }
                instance = existing;
            }
            else
            {
                instance = EnsureWorker();
            }
            long reqId = Interlocked.Increment(ref _nextReqId);
            var envelope = new JsonObject
            {
                ["reqId"] = reqId,
                ["request"] = request.DeepClone()
            };
            string wire = envelope.ToJsonString();

            if (deadline.IsCancellationRequested)
            {
                if (cancel.IsCancellationRequested) throw new OperationCanceledException(cancel);
                throw new TimeoutException(DesktopWorker.TimeoutMessage(request.Str("op"), timeout));
            }

            // Bind kill strictly to this immutable generation so a late timeout can never harm a replacement worker.
            using var killReg = deadline.Token.Register(() => TerminateInstance(instance));

            string? replyLine;
            try
            {
                await instance.Process.StandardInput.WriteLineAsync(wire).WaitAsync(deadline.Token).ConfigureAwait(false);
                await instance.Process.StandardInput.FlushAsync().WaitAsync(deadline.Token).ConfigureAwait(false);
                replyLine = await DesktopWorker.ReadLineBoundedAsync(instance.Process.StandardOutput, _maxResponseChars)
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (deadline.IsCancellationRequested)
            {
                DiscardInstance(instance);
                if (cancel.IsCancellationRequested) throw new OperationCanceledException(cancel);
                throw new TimeoutException(DesktopWorker.TimeoutMessage(request.Str("op"), timeout), ex);
            }
            catch
            {
                DiscardInstance(instance);
                throw;
            }

            if (deadline.IsCancellationRequested)
            {
                DiscardInstance(instance);
                if (cancel.IsCancellationRequested) throw new OperationCanceledException(cancel);
                throw new TimeoutException(DesktopWorker.TimeoutMessage(request.Str("op"), timeout));
            }

            if (replyLine is null)
            {
                DiscardInstance(instance);
                throw new InvalidOperationException("The seat worker exited before returning a result.");
            }

            bool protocolFatal = false;
            bool recycleRequested = false;
            try
            {
                var result = DesktopWorker.ParseResult(replyLine, expectedReqId: reqId);
                if (result.Bool("_recycleWorker") == true)
                {
                    recycleRequested = true;
                    result.Remove("_recycleWorker");
                }
                if (isWatchStart)
                {
                    instance.ActiveWatchId = result.Bool("ok") == true && result.Bool("focused") == true
                        && result["watchId"]?.GetValue<long>() is long wid && wid > 0 ? wid : 0;
                }
                else if (!isWatchCheck)
                {
                    instance.ActiveWatchId = 0;
                }
                return result;
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("did not match the request identity", StringComparison.Ordinal)
                || ex.Message.Contains("returned no valid result", StringComparison.Ordinal)
                || ex.Message.Contains("Refusing desktop access", StringComparison.Ordinal))
            {
                protocolFatal = true;
                DiscardInstance(instance);
                throw;
            }
            finally
            {
                // Account for every valid correlated reply (both ok:true and business ok:false)
                // so repeated failing UIA calls still honor request-count and memory rotation caps.
                // While a focus watch is active in this generation, defer count/age rotation until stop so watchId stays
                // intact across request-count/lifetime boundaries; private memory and dirty-worker limits apply immediately.
                if (!protocolFatal)
                {
                    if (!isWatchCheck) instance.RequestCount++;
                    instance.LastUsedUtc = DateTime.UtcNow;
                    if (recycleRequested || (instance.ActiveWatchId > 0 ? ExceedsMemoryLimit(instance) : ShouldRotateAfterRequest(instance)))
                        DiscardInstance(instance);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private WorkerInstance EnsureWorker()
    {
        var existing = Volatile.Read(ref _current);
        if (existing is not null && IsHealthy(existing))
            return existing;
        if (existing is not null) DiscardInstance(existing);

        var info = _startInfoFactory();
        var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the seat inspection worker.");
        ExecutionJobObject? job = null;
        try
        {
            job = new ExecutionJobObject();
            job.Assign(process);
        }
        catch
        {
            job?.Dispose();
            job = null;
        }
        var now = DateTime.UtcNow;
        var instance = new WorkerInstance
        {
            Process = process,
            Job = job,
            Generation = Interlocked.Increment(ref _nextGeneration),
            StartedUtc = now,
            LastUsedUtc = now,
            StderrDrain = DesktopWorker.DrainStderrAsync(process.StandardError)
        };
        Volatile.Write(ref _current, instance);
        return instance;
    }

    private static bool IsExited(WorkerInstance instance)
    {
        try { return instance.Process.HasExited; }
        catch { return true; }
    }

    private bool IsHealthy(WorkerInstance instance)
    {
        if (Volatile.Read(ref instance.Killed) != 0) return false;
        try
        {
            if (instance.Process.HasExited) return false;
            var now = DateTime.UtcNow;
            if (now - instance.LastUsedUtc > _maxIdle) return false;
            if (now - instance.StartedUtc > _maxLifetime) return false;
            if (instance.RequestCount >= _maxRequests) return false;
            return true;
        }
        catch { return false; }
    }

    private bool ExceedsMemoryLimit(WorkerInstance instance)
    {
        try
        {
            // Process.PrivateMemorySize64 snapshots every process on the machine; read this worker's counters directly.
            return Core.Native.ProcessFacts.PrivateBytes(instance.Process.SafeHandle) >= _maxPrivateBytes;
        }
        catch { return true; }
    }

    private bool ShouldRotateAfterRequest(WorkerInstance instance)
    {
        if (instance.RequestCount >= _maxRequests) return true;
        if (DateTime.UtcNow - instance.StartedUtc >= _maxLifetime) return true;
        return ExceedsMemoryLimit(instance);
    }

    private void RecycleIfIdle()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (!_gate.Wait(0)) return;
        try
        {
            if (_current is { } instance && DateTime.UtcNow - instance.LastUsedUtc >= _maxIdle)
                DiscardInstance(instance);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void DiscardInstance(WorkerInstance instance)
    {
        Interlocked.CompareExchange(ref _current, null, instance);
        TerminateInstance(instance);
    }

    private static void TerminateInstance(WorkerInstance instance)
    {
        if (Interlocked.Exchange(ref instance.Killed, 1) != 0) return;
        try { instance.Process.StandardInput.Close(); } catch { }
        try { instance.Job?.Terminate(); } catch { }
        DesktopWorker.TryKillProcess(instance.Process);
        try { instance.Job?.Dispose(); } catch { }
        try { instance.Process.Dispose(); } catch { }
    }

    public void Shutdown()
    {
        var snapshot = Interlocked.Exchange(ref _current, null);
        if (snapshot is not null) TerminateInstance(snapshot);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _idleTimer.Dispose();
        Shutdown();
        _gate.Dispose();
    }
}
