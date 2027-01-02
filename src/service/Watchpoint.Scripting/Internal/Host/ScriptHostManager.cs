using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.HostProtocol;

namespace Watchpoint.Scripting.Internal.Host;

/// <summary>
/// The node's script host (SCR §4–§6). One script host process per node, started on first use through IHO's
/// <see cref="ProcessSupervisor"/> (ready, liveness, restart delays, crash loop) under the machine's resource limiter (2 GB).
/// Keeps the published scripts and deploys them into every new host session; buffers invocations while a script is not
/// deployed; applies the failure policy (suspension) and redeploys a script whose isolate died.
/// </summary>
internal sealed class ScriptHostManager : IScriptHost, IAsyncDisposable
{
    /// <summary>The protocol version the node speaks.</summary>
    public const uint Protocol = 1;

    /// <summary>The environment variable of the one-time session token.</summary>
    public const string TokenVariable = "WATCHPOINT_SCRIPT_HOST_TOKEN";

    /// <summary>The largest JSON payload of one message (1 MiB, SCR §4).</summary>
    public const int MaxPayloadBytes = 1024 * 1024;

    /// <summary>How many scripts load at the same time: one that loads slowly does not hold up the others.</summary>
    public const int LoadingAtOnce = 4;

    private readonly Lock _gate = new();
    private readonly ScriptingOptions _options;
    private readonly IScriptApiDispatcher? _dispatcher;
    private readonly IScriptingLicence? _licence;
    private readonly IReadOnlyList<IScriptObserver> _observers;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ScriptingMetrics _metrics;
    private readonly ProcessSupervisor _supervisor;
    private readonly FailurePolicy _failures;
    private readonly EventBuffer _buffer;
    private readonly Dictionary<Guid, ScriptDocument> _published = [];
    private readonly Dictionary<Guid, ITimer> _cooldowns = [];
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _turns = new();
    private readonly CancellationTokenSource _stopping = new();
    private int _disposed;
    private CancellationToken _held = CancellationToken.None;
    private TaskCompletionSource<HostLink> _ready = NewReady();
    private HostLink? _link;
    private string _v8Version = string.Empty;

    public ScriptHostManager(
        ScriptingOptions options,
        IHostProcessLauncher launcher,
        string endpoint,
        IScriptApiDispatcher? dispatcher,
        IScriptingLicence? licence,
        IEnumerable<IScriptObserver> observers,
        TimeProvider time,
        ILogger logger,
        ScriptingMetrics? metrics = null)
    {
        _options = options;
        _dispatcher = dispatcher;
        _licence = licence;
        _observers = [.. observers];
        _time = time;
        _logger = logger;
        _metrics = metrics ?? new ScriptingMetrics();
        _failures = new FailurePolicy(options.SuspendAfterFailures, options.FailureWindow, time);
        _buffer = new EventBuffer(options.BufferPerScript);
        Endpoint = endpoint;
        var settings = new ProcessSupervisorSettings(options.ReadyTimeout, options.LivenessTimeout, options.RestartDelays, options.CrashLoopCount, options.CrashLoopWindow, options.CrashLoopCooldown);
        _supervisor = new ProcessSupervisor("script-host", settings, launcher, Start, time);
        _supervisor.Changed += OnSupervisorChanged;
    }

    /// <summary>Gets the link endpoint the host connects to.</summary>
    public string Endpoint { get; }

    /// <summary>Gets the supervisor of the host process.</summary>
    public ProcessSupervisor Supervisor => _supervisor;

    public HostState State => _supervisor.State;

    /// <summary>Gets the invocations dropped from full buffers.</summary>
    public long BufferDropped
    {
        get
        {
            lock (_gate)
            {
                return _buffer.Dropped;
            }
        }
    }

    /// <summary>The host program: the configured one, else <c>script-host/Watchpoint.ScriptHost</c> under the node's folder.</summary>
    public static string ResolveProgram(string configured) =>
        configured.Length > 0 ? configured : Path.Combine(AppContext.BaseDirectory, "script-host", OperatingSystem.IsWindows() ? "Watchpoint.ScriptHost.exe" : "Watchpoint.ScriptHost");

    // ---------------------------------------------------------------- IScriptHost

    public async Task<Result<ScriptDeployment>> DeployAsync(ScriptDocument script, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(script);

        // First: switching a script off never fails.
        if (!script.Enabled)
        {
            await UndeployAsync(script.ScriptId, ct).ConfigureAwait(false);
            return new ScriptDeployment(script.ScriptId, 0, [], TimeSpan.Zero);
        }

        if (_licence is not { IsScriptingLicensed: true })
        {
            return Error.Forbidden(ScriptErrors.LicenceMissing);
        }

        if (Validate(script) is { } invalid)
        {
            return invalid;
        }

        HostLink link;
        try
        {
            link = await ReadyLinkAsync(ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return Error.Unavailable(ScriptErrors.HostUnavailable);
        }

        DeployResult result;
        using (await TurnAsync(script.ScriptId, ct).ConfigureAwait(false))
        {
            result = await DeployIntoAsync(link, script, ct).ConfigureAwait(false);
            if (!result.Ok)
            {
                ScriptingLog.DeployFailed(_logger, script.Key, script.Version, result.Error?.Message ?? string.Empty);
                return ScriptResults.ToError(result.Error ?? new ScriptError { Code = ScriptErrors.ScriptError });
            }

            lock (_gate)
            {
                _published[script.ScriptId] = script;
            }

            // A new version has not failed yet.
            Unsuspend(script);
        }

        await FlushAsync(link, script.ScriptId).ConfigureAwait(false);
        return new ScriptDeployment(script.ScriptId, script.Version, [.. result.Handlers], TimeSpan.FromMilliseconds(result.ElapsedMs));
    }

    public async Task UndeployAsync(Guid scriptId, CancellationToken ct)
    {
        // At once, and again when a deployment that is going on is over.
        Withdraw(scriptId);
        using var turn = await TurnAsync(scriptId, ct).ConfigureAwait(false);
        var link = Withdraw(scriptId);
        if (link is { HasEnded: false })
        {
            await IgnoreEndAsync(link.UndeployAsync(scriptId, ct)).ConfigureAwait(false);
        }
    }

    /// <summary>Makes the node forget a script: nothing of it is started or answered any more.</summary>
    private HostLink? Withdraw(Guid scriptId)
    {
        HostLink? link;
        IReadOnlyList<EventBuffer.Buffered> buffered;
        lock (_gate)
        {
            _published.Remove(scriptId);
            EndCooldown(scriptId);
            buffered = _buffer.Take(scriptId);
            link = _link;
        }

        _failures.Forget(scriptId);
        _metrics.Forget(scriptId.ToString("D"));
        foreach (var item in buffered)
        {
            item.Done.TrySetResult(ScriptResults.Refused(ScriptErrors.HostUnavailable, "The script was removed."));
        }

        link?.Forget(scriptId);
        return link;
    }

    private void EndCooldown(Guid scriptId)
    {
        if (_cooldowns.Remove(scriptId, out var cooldown))
        {
            cooldown.Dispose();
        }
    }

    /// <summary>Ends the suspension of a script, if there is one.</summary>
    private bool Unsuspend(ScriptDocument script)
    {
        lock (_gate)
        {
            EndCooldown(script.ScriptId);
        }

        if (!_failures.Resume(script.ScriptId))
        {
            return false;
        }

        ScriptingLog.Resumed(_logger, script.Key);
        foreach (var observer in _observers)
        {
            observer.OnResumed(script.ScriptId);
        }

        return true;
    }

    public async Task<ScriptInvocationResult> InvokeAsync(ScriptInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (Encoding.UTF8.GetByteCount(invocation.Payload) > MaxPayloadBytes)
        {
            return ScriptResults.Refused(ScriptErrors.PayloadTooLarge, $"The payload exceeds {MaxPayloadBytes} bytes.");
        }

        ScriptDocument? script;
        HostLink? link;
        Task<ScriptInvocationResult>? buffered = null;
        lock (_gate)
        {
            if (!_published.TryGetValue(invocation.ScriptId, out script))
            {
                return ScriptResults.Refused(ScriptErrors.HostUnavailable, "The script is not deployed.");
            }

            if (_failures.IsSuspended(invocation.ScriptId))
            {
                return ScriptResults.Refused(ScriptErrors.Suspended, "The script is suspended.");
            }

            link = _link;
            if (link is null || link.HasEnded || link.DeployedVersion(invocation.ScriptId) == 0)
            {
                buffered = _buffer.Add(invocation);
            }
        }

        if (buffered is not null)
        {
            _supervisor.Start();
            return await buffered.WaitAsync(ct).ConfigureAwait(false);
        }

        return await RunAsync(link!, script, invocation, ct).ConfigureAwait(false);
    }

    public async Task<Result> ResumeAsync(Guid scriptId, CancellationToken ct)
    {
        ScriptDocument? script;
        HostLink? link;
        lock (_gate)
        {
            if (!_published.TryGetValue(scriptId, out script))
            {
                return Error.NotFound(CommonErrorCodes.NotFound.Value);
            }

            link = _link;
        }

        if (Unsuspend(script) && link is not null)
        {
            await SettleAsync(link, scriptId, ct).ConfigureAwait(false);
        }

        return Result.Success();
    }

    public ScriptRuntimeState? GetState(Guid scriptId)
    {
        lock (_gate)
        {
            return _published.TryGetValue(scriptId, out var script)
                ? new ScriptRuntimeState(scriptId, script.Version, _link?.DeployedVersion(scriptId) == script.Version, _failures.IsSuspended(scriptId), _failures.Recent(scriptId), _buffer.Count(scriptId))
                : null;
        }
    }

    // ---------------------------------------------------------------- the host session

    /// <summary>
    /// Serves one session of the host (SCR §4): Hello with the one-time token and a protocol this node speaks, Welcome, then the
    /// published scripts are deployed again (crash recovery) and buffered invocations delivered. Returns when the session ends.
    /// </summary>
    public async Task AcceptAsync(IAsyncStreamReader<HostMessage> requests, IAsyncStreamWriter<NodeMessage> responses, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(responses);
        if (!await requests.MoveNext(ct).ConfigureAwait(false) || requests.Current.BodyCase != HostMessage.BodyOneofCase.Hello)
        {
            ScriptingLog.SessionRefused(_logger, "the first message was not Hello");
            return;
        }

        var hello = requests.Current.Hello;
        var generation = _supervisor.Accept(hello.SessionToken);
        if (generation == 0)
        {
            ScriptingLog.SessionRefused(_logger, "invalid session token");
            return;
        }

        if (hello.MinProtocol > Protocol || hello.MaxProtocol < Protocol)
        {
            ScriptingLog.SessionRefused(_logger, string.Create(CultureInfo.InvariantCulture, $"protocol {hello.MinProtocol}–{hello.MaxProtocol} not supported"));
            _supervisor.Fail(generation, "protocol");
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping.Token, Held);
        var link = new HostLink(generation, responses, _time, stop.Token);
        link.Strayed = id => _ = SettleAsync(link, id, CancellationToken.None);
        var writer = link.RunWriterAsync(stop.Token);
        await link.SendAsync(
            new NodeMessage
            {
                Welcome = new Welcome { Protocol = Protocol, MaxPayloadBytes = MaxPayloadBytes, StatusIntervalMs = (uint)_options.StatusInterval.TotalMilliseconds },
            },
            stop.Token).ConfigureAwait(false);
        _v8Version = hello.V8Version;
        _supervisor.Ready(generation);
        TaskCompletionSource<HostLink> ready;
        lock (_gate)
        {
            _link = link;
            ready = _ready;
        }

        ready.TrySetResult(link);
        _ = RecoverAsync(link);
        try
        {
            while (await requests.MoveNext(stop.Token).ConfigureAwait(false))
            {
                var message = requests.Current;
                if (!link.TryComplete(message))
                {
                    Handle(link, message);
                }
            }
        }
        catch (Exception ex) when (ex is RpcException or IOException or OperationCanceledException)
        {
            // The link dropped; the supervisor restarts the host.
        }
        finally
        {
            link.End();
            DropLink(link);
            if (!_stopping.IsCancellationRequested)
            {
                _supervisor.LinkLost(generation);
            }

            await stop.CancelAsync().ConfigureAwait(false);
            await IgnoreEndAsync(writer).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Says how long this node may run scripts (SCR §6): from the end of <paramref name="held"/> no call of a script is answered any more, also none
    /// that was asked before. Without it there is no end.
    /// </summary>
    public void Hold(CancellationToken held)
    {
        lock (_gate)
        {
            _held = held;
        }
    }

    /// <summary>Gets whether it has a script, while this node may run them; <see langword="null"/> while it may not.</summary>
    public bool? Runs
    {
        get
        {
            lock (_gate)
            {
                return _held.CanBeCanceled && !_held.IsCancellationRequested ? _published.Count > 0 : null;
            }
        }
    }

    /// <summary>Another node runs the scripts now: ends the process at once and forgets everything of them.</summary>
    public void Release()
    {
        List<Guid> scripts;
        lock (_gate)
        {
            scripts = [.. _published.Keys];
        }

        _supervisor.Halt();
        foreach (var script in scripts)
        {
            Withdraw(script);
        }
    }

    /// <summary>Stops the host: Shutdown, then kill after the grace period.</summary>
    public Task StopAsync(CancellationToken ct) => Volatile.Read(ref _disposed) == 0 ? EndAsync(ct) : Task.CompletedTask;

    private async Task EndAsync(CancellationToken ct)
    {
        HostLink? link;
        lock (_gate)
        {
            link = _link;
        }

        if (link is not null)
        {
            await link.SendAsync(new NodeMessage { Shutdown = new Shutdown { Reason = "node stopping" } }, ct).ConfigureAwait(false);
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        await _supervisor.StopAsync(_options.ShutdownGrace, ct).ConfigureAwait(false);
    }

    /// <summary>May come twice: the services hold the manager under two types.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await EndAsync(CancellationToken.None).ConfigureAwait(false);
        lock (_gate)
        {
            foreach (var timer in _cooldowns.Values)
            {
                timer.Dispose();
            }

            _cooldowns.Clear();
        }

        _stopping.Dispose();
        _metrics.Dispose();
    }

    // ---------------------------------------------------------------- internals

    private CancellationToken Held
    {
        get
        {
            lock (_gate)
            {
                return _held;
            }
        }
    }

    /// <summary>Waits until nothing else deploys or removes this script: the host answers in the order the versions finish loading, not in that of the requests.</summary>
    private async Task<IDisposable> TurnAsync(Guid scriptId, CancellationToken ct)
    {
        var turn = _turns.GetOrAdd(scriptId, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct).ConfigureAwait(false);
        return new Turn(turn);
    }

    private HostProcessStart Start(string token) =>
        new("script-host", ResolveProgram(_options.HostProgram), ["--pipe", Endpoint], new Dictionary<string, string> { [TokenVariable] = token }, new HostResourceLimits(_options.MemoryLimitMb));

    private async Task<HostLink> ReadyLinkAsync(CancellationToken ct)
    {
        Task<HostLink> ready;
        lock (_gate)
        {
            if (_link is { HasEnded: false } link)
            {
                return link;
            }

            ready = _ready.Task;
        }

        _supervisor.Start();
        return await ready.WaitAsync(_options.DeployTimeout, _time, ct).ConfigureAwait(false);
    }

    private async Task<DeployResult> DeployIntoAsync(HostLink link, ScriptDocument script, CancellationToken ct)
    {
        DeployResult result;
        try
        {
            result = await link.DeployAsync(script, _options.DeployTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            result = new DeployResult { Ok = false, Error = new ScriptError { Code = ScriptErrors.HostUnavailable, Message = "The script host did not answer." } };
        }

        if (result.Ok)
        {
            ScriptingLog.Deployed(_logger, script.Key, script.Version, result.ElapsedMs);
        }

        return result;
    }

    /// <summary>A new session: deploy every published, not suspended script again and deliver what was buffered.</summary>
    private async Task RecoverAsync(HostLink link)
    {
        List<Guid> scripts;
        lock (_gate)
        {
            scripts = [.. _published.Keys];
        }

        var deployed = 0;
        await Parallel.ForEachAsync(scripts, new ParallelOptions { MaxDegreeOfParallelism = LoadingAtOnce }, async (script, _) =>
        {
            if (await SettleAsync(link, script, CancellationToken.None).ConfigureAwait(false))
            {
                Interlocked.Increment(ref deployed);
            }
        }).ConfigureAwait(false);
        ScriptingLog.HostReady(_logger, _v8Version, deployed);
    }

    /// <summary>
    /// Makes the host run what is published: that version, or nothing when the script was removed or is suspended. What the host runs instead, because
    /// it loaded after the node gave it up, goes in either case. Returns whether the published version runs.
    /// </summary>
    private async Task<bool> SettleAsync(HostLink link, Guid scriptId, CancellationToken ct)
    {
        using (await TurnAsync(scriptId, ct).ConfigureAwait(false))
        {
            if (link.HasEnded)
            {
                return false;
            }

            var script = Find(scriptId);
            var runs = script is not null && !_failures.IsSuspended(scriptId) && (link.DeployedVersion(scriptId) == script.Version || await RedeployAsync(link, script, ct).ConfigureAwait(false));
            if (!runs)
            {
                if (link.HasStray(scriptId) || link.DeployedVersion(scriptId) != 0)
                {
                    await IgnoreEndAsync(link.UndeployAsync(scriptId, ct)).ConfigureAwait(false);
                }

                return false;
            }
        }

        await FlushAsync(link, scriptId).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> RedeployAsync(HostLink link, ScriptDocument script, CancellationToken ct)
    {
        var result = await DeployIntoAsync(link, script, ct).ConfigureAwait(false);
        if (!result.Ok)
        {
            ScriptingLog.DeployFailed(_logger, script.Key, script.Version, result.Error?.Message ?? string.Empty);
        }

        return result.Ok;
    }

    /// <summary>Delivers the buffered invocations of a script, in order; those older than its skipStaleAfter are skipped.</summary>
    private async Task FlushAsync(HostLink link, Guid scriptId)
    {
        IReadOnlyList<EventBuffer.Buffered> items;
        ScriptDocument? script;
        lock (_gate)
        {
            items = _buffer.Take(scriptId);
            _published.TryGetValue(scriptId, out script);
        }

        if (items.Count == 0 || script is null)
        {
            return;
        }

        var now = _time.GetUtcNow();
        var runs = new List<Task>(items.Count);
        foreach (var item in items)
        {
            if (script.SkipStaleAfter is { } stale && now - item.Invocation.OccurredAt > stale)
            {
                item.Done.TrySetResult(ScriptResults.Skipped($"The event is older than the script's skipStaleAfter ({stale})."));
                continue;
            }

            // Sent in order; the host queues them in the order received.
            runs.Add(CompleteAsync(item, RunAsync(link, script, item.Invocation, CancellationToken.None)));
        }

        await Task.WhenAll(runs).ConfigureAwait(false);

        static async Task CompleteAsync(EventBuffer.Buffered item, Task<ScriptInvocationResult> run) => item.Done.TrySetResult(await run.ConfigureAwait(false));
    }

    private async Task<ScriptInvocationResult> RunAsync(HostLink link, ScriptDocument script, ScriptInvocation invocation, CancellationToken ct)
    {
        InvocationResult raw;
        try
        {
            raw = await link.InvokeAsync(invocation, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            raw = new InvocationResult { Ok = false, Error = new ScriptError { Code = ScriptErrors.HostUnavailable, Message = "The script host process ended." } };
        }

        var result = ScriptResults.From(raw);
        _metrics.Invocation(script.ScriptId.ToString("D"), result.Outcome.ToString().ToLowerInvariant(), result.Duration.TotalMilliseconds);
        if (!raw.Ok && raw.Error is { } error)
        {
            Failed(script, invocation.HandlerId, error);
        }

        return result;
    }

    private void Failed(ScriptDocument script, string handler, ScriptError error)
    {
        if (!ScriptResults.Counts(error.Code))
        {
            return;
        }

        ScriptingLog.InvocationFailed(_logger, script.Key, handler, error.Code + ": " + error.Message);
        if (ScriptResults.IsLimit(error.Code))
        {
            ScriptingLog.LimitBreached(_logger, script.Key, error.Code);
        }

        var failures = _failures.Record(script.ScriptId);
        if (failures > 0)
        {
            Suspend(script, failures);
        }
    }

    private void Suspend(ScriptDocument script, int failures)
    {
        ScriptingLog.Suspended(_logger, script.Key, failures);
        foreach (var observer in _observers)
        {
            observer.OnSuspended(script.ScriptId, script.Key, failures);
        }

        HostLink? link;
        IReadOnlyList<EventBuffer.Buffered> buffered;
        lock (_gate)
        {
            link = _link;
            buffered = _buffer.Take(script.ScriptId);
            if (_options.SuspendCooldown is { } cooldown)
            {
                _cooldowns[script.ScriptId] = _time.CreateTimer(_ => _ = ResumeAsync(script.ScriptId, CancellationToken.None), null, cooldown, Timeout.InfiniteTimeSpan);
            }
        }

        foreach (var item in buffered)
        {
            item.Done.TrySetResult(ScriptResults.Refused(ScriptErrors.Suspended, "The script is suspended."));
        }

        // A suspended script does not run at all (timers included) until it is resumed.
        if (link is not null)
        {
            _ = SettleAsync(link, script.ScriptId, CancellationToken.None);
        }
    }

    private void Handle(HostLink link, HostMessage message)
    {
        switch (message.BodyCase)
        {
            case HostMessage.BodyOneofCase.ApiCall:
                _ = DispatchAsync(link, message.ApiCall);
                break;
            case HostMessage.BodyOneofCase.Log when Find(message.Log.ScriptId) is { } script:
                ScriptingLog.ScriptLog(_logger, script.Key, message.Log.Message);
                foreach (var observer in _observers)
                {
                    observer.OnLog(script.ScriptId, message.Log.InvocationId, (int)message.Log.Level, message.Log.Message);
                }

                break;
            case HostMessage.BodyOneofCase.Status:
                _supervisor.Alive(link.Generation);
                foreach (var status in message.Status.Scripts)
                {
                    _metrics.Status(status.ScriptId, status.QueueDepth, (long)status.HeapBytes);
                }

                break;
            case HostMessage.BodyOneofCase.TimerFired when !message.TimerFired.Ok && Find(message.TimerFired.ScriptId) is { } script:
                Failed(script, string.Create(CultureInfo.InvariantCulture, $"timer:{message.TimerFired.TimerId}"), message.TimerFired.Error ?? new ScriptError { Code = ScriptErrors.ScriptError });
                break;
            case HostMessage.BodyOneofCase.Fault when Find(message.Fault.ScriptId) is { } script:
                OnFault(link, script, message.Fault);
                break;
            default:
                // Metrics, compile results (T8.05), inspector frames (T8.06).
                break;
        }
    }

    /// <summary>An isolate died (heap limit): it counts as a failure and the script is deployed again unless that suspended it.</summary>
    private void OnFault(HostLink link, ScriptDocument script, ScriptFault fault)
    {
        var error = fault.Error ?? new ScriptError { Code = ScriptErrors.ScriptError };
        ScriptingLog.IsolateFaulted(_logger, script.Key, error.Code + ": " + error.Message);
        if (link.DeployedVersion(script.ScriptId) == fault.Version)
        {
            link.MarkUndeployed(script.ScriptId);
        }

        Failed(script, "isolate", error);
        if (!_failures.IsSuspended(script.ScriptId))
        {
            _ = SettleAsync(link, script.ScriptId, CancellationToken.None);
        }
    }

    private async Task DispatchAsync(HostLink link, ApiCall call)
    {
        var result = new ApiResult { CallId = call.CallId };
        var script = Guid.TryParse(call.ScriptId, out var id) ? link.Running(id, call.Version) : null;
        if (script is null)
        {
            result.Error = new ScriptError { Code = ScriptErrors.HostUnavailable, Message = "The script is not deployed." };
        }
        else if (link.Session.IsCancellationRequested)
        {
            return;
        }
        else if (Encoding.UTF8.GetByteCount(call.Args) > MaxPayloadBytes)
        {
            result.Error = new ScriptError { Code = ScriptErrors.PayloadTooLarge, Message = $"The arguments exceed {MaxPayloadBytes} bytes." };
        }
        else if (_dispatcher is null)
        {
            result.Error = new ScriptError { Code = ScriptErrors.ApiUnknownMethod, Message = $"The API method {call.Method} is not available." };
        }
        else
        {
            var run = link.RunOf(script.ScriptId, call.InvocationId);
            var outcome = await _dispatcher.DispatchAsync(
                new ScriptApiCall(script.ScriptId, script.Key, script.Version, script.Identity, run is null ? string.Empty : call.InvocationId, call.Method, call.Args) { Run = run, MaxPending = script.Limits.MaxPendingCalls, HttpEndpoints = script.HttpEndpoints, EventTypes = script.EventTypes },
                link.Session).ConfigureAwait(false);
            if (outcome.IsSuccess && Encoding.UTF8.GetByteCount(outcome.Value) > MaxPayloadBytes)
            {
                result.Error = new ScriptError { Code = ScriptErrors.PayloadTooLarge, Message = $"The result of {call.Method} exceeds {MaxPayloadBytes} bytes." };
            }
            else if (outcome.IsSuccess)
            {
                result.Ok = true;
                result.Result = outcome.Value;
            }
            else
            {
                result.Error = new ScriptError { Code = outcome.Error.Code.Value, Message = outcome.Error.DeveloperDetail ?? outcome.Error.Code.Value, Details = ScriptResults.DetailsOf(outcome.Error) };
            }
        }

        await link.SendAsync(new NodeMessage { ApiResult = result }, link.Session).ConfigureAwait(false);
    }

    private ScriptDocument? Find(string scriptId) => Guid.TryParse(scriptId, out var id) ? Find(id) : null;

    private ScriptDocument? Find(Guid scriptId)
    {
        lock (_gate)
        {
            return _published.GetValueOrDefault(scriptId);
        }
    }

    /// <summary>Forgets a session (<see langword="null"/>: the current one); until the next one, invocations are buffered.</summary>
    private void DropLink(HostLink? link)
    {
        lock (_gate)
        {
            if (_link is null || (link is not null && !ReferenceEquals(_link, link)))
            {
                return;
            }

            _link = null;
            if (_ready.Task.IsCompleted)
            {
                _ready = NewReady();
            }
        }
    }

    private void OnSupervisorChanged(object? sender, SupervisorEventArgs e)
    {
        if (e.State != HostState.Ready)
        {
            // The host is gone, though its session may take a moment to end: nothing is deployed any more.
            DropLink(null);
        }

        switch (e.Event.Kind)
        {
            case "exited":
                ScriptingLog.HostExited(_logger, e.Event.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? e.Event.Detail);
                break;
            case "crashLoop":
                ScriptingLog.CrashLoop(_logger, _options.CrashLoopCooldown);
                break;
            default:
                break;
        }
    }

    private static Error? Validate(ScriptDocument script)
    {
        if (script.Modules.All(m => m.Specifier != script.Entry))
        {
            return Error.Create(ErrorKind.Validation, ScriptErrors.ApiInvalidArguments, ("message", $"The entry {script.Entry} is not one of the modules."));
        }

        return script.Version <= 0 ? Error.Create(ErrorKind.Validation, ScriptErrors.ApiInvalidArguments, ("message", "The version must be positive.")) : null;
    }

    private static async Task IgnoreEndAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or RpcException or IOException or InvalidOperationException)
        {
            // The session ended meanwhile.
        }
    }

    private static TaskCompletionSource<HostLink> NewReady() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Turn(SemaphoreSlim turn) : IDisposable
    {
        public void Dispose() => turn.Release();
    }
}
