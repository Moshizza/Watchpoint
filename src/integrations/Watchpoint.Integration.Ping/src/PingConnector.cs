using Watchpoint.Integration.Sdk.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Ping.Checks;
using Watchpoint.Integration.Ping.Evaluation;
using Watchpoint.Integration.Sdk;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Ping;

/// <summary>The checks a connector instance runs; replaced by fakes in unit tests.</summary>
internal sealed class PingCheckSet
{
    public required ITargetCheck Icmp { get; init; }

    public required ITargetCheck Tcp { get; init; }

    public required ITargetCheck Http { get; init; }

    public required IEchoSender Echo { get; init; }

    public required IHostResolver Resolver { get; init; }

    public static PingCheckSet Create(IConnectorContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new PingCheckSet
        {
            Icmp = new IcmpCheck(SystemEchoSender.Instance, DnsResolver.Instance, context.Time, IcmpCheck.DefaultSpacing),
            Tcp = new TcpCheck(),
            Http = new HttpCheck(context.Http, context.Secrets, TlsCertificateProbe.Instance, context.Time)
            {
                Tracing = () => context.Logging.CreateLogger<PingConnector>().IsEnabled(LogLevel.Trace),
            },
            Echo = SystemEchoSender.Instance,
            Resolver = DnsResolver.Instance,
        };
    }

    public ITargetCheck For(CheckKind kind) => kind switch
    {
        CheckKind.Icmp => Icmp,
        CheckKind.Tcp => Tcp,
        _ => Http,
    };
}

/// <summary>The runtime state of one target.</summary>
internal sealed class TargetRuntime(PingTarget target, int position)
{
    private readonly Lock _skipLock = new();
    private int _running;
    private bool _onTime;
    private bool _skipping;

    public PingTarget Target { get; } = target;

    public int Position { get; } = position;

    public TargetEvaluator Evaluator { get; private set; } = new(target);

    public List<TargetRuntime> Children { get; } = [];

    public TargetRuntime? Parent { get; set; }

    public CheckResult? Last { get; set; }

    public DeviceKey Key => new(PingConnector.ServerNativeId, Target.Id);

    /// <summary>Nothing is known of the target any more.</summary>
    public void Forget() => Evaluator = new(Target);

    public bool TryEnter() => Interlocked.CompareExchange(ref _running, 1, 0) == 0;

    public void Exit() => Volatile.Write(ref _running, 0);

    /// <summary>A scheduled round begins. Two in a row without a skip between them end the trouble <see cref="Skipped"/> speaks of.</summary>
    /// <returns>Whether that trouble ends with this one.</returns>
    public bool OnTime()
    {
        lock (_skipLock)
        {
            var over = _skipping && _onTime;
            _skipping = _skipping && !_onTime;
            _onTime = true;
            return over;
        }
    }

    /// <summary>A scheduled round was skipped.</summary>
    /// <returns>Whether that is news: the first skip since the rounds were on time.</returns>
    public bool Skipped()
    {
        lock (_skipLock)
        {
            var news = !_skipping;
            _skipping = true;
            _onTime = false;
            return news;
        }
    }

    /// <summary>Whether this target or an ancestor is down (the target is then masked as unknown, reason parentDown).</summary>
    public bool ParentDown()
    {
        for (var parent = Parent; parent is not null; parent = parent.Parent)
        {
            if (parent.Evaluator.Own == TargetStatus.Down)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether an ancestor fails its checks, but not for long enough to be down.</summary>
    public bool ParentFailing()
    {
        for (var parent = Parent; parent is not null; parent = parent.Parent)
        {
            if (parent.Evaluator.Failing)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Ping / TCP / HTTP check connector (spec C-PING): every configured target becomes a device whose reachability is checked on a
/// schedule and evaluated with thresholds and hysteresis.
/// </summary>
[Connector("ping.server")]
public sealed partial class PingConnector : ConnectorBase, IStateRefresh, ICommandExecutor, IDiagnostics
{
    /// <summary>The native id of the connection's single server ("Network checks").</summary>
    public const string ServerNativeId = "checks";

    /// <summary>The command that runs an immediate check of a target.</summary>
    public const string RefreshCommand = "health.refresh";

    internal const string InventoryHashKey = "inventory.hash";
    internal const string TypeVersion = "1.0.0";
    internal const int TestTargetLimit = 5;

    private readonly Func<IConnectorContext, PingCheckSet> _checkFactory;
    private readonly List<IDisposable> _jobs = [];
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();
    private readonly Lock _stateLock = new();
    private PingSettings _settings = PingSettings.Empty;
    private Dictionary<string, TargetRuntime> _targets = new(StringComparer.Ordinal);
    private PingCheckSet _checks = null!;
    private CancellationTokenSource? _runCts;
    private long _skipped;
    private long _checksRun;
    private double _checkMsTotal;
    private int _down;

    /// <summary>Creates a connector with the real ICMP, TCP and HTTP checks.</summary>
    public PingConnector()
        : this(PingCheckSet.Create)
    {
    }

    internal PingConnector(Func<IConnectorContext, PingCheckSet> checkFactory) => _checkFactory = checkFactory;

    /// <inheritdoc />
    protected override string RootServerNativeId => ServerNativeId;

    internal PingSettings Settings => _settings;

    internal IReadOnlyCollection<TargetRuntime> Targets => _targets.Values;

    internal long SkippedRounds => Interlocked.Read(ref _skipped);

    /// <inheritdoc />
    public override async ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
    {
        var result = await base.InitializeAsync(context, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return result;
        }

        var parsed = PingSettingsParser.Parse(context.Settings);
        if (!parsed.IsSuccess)
        {
            return Result.Failure(parsed.Error);
        }

        _settings = parsed.Value;
        _targets = new Dictionary<string, TargetRuntime>(StringComparer.Ordinal);
        var position = 0;
        foreach (var target in _settings.Targets)
        {
            _targets[target.Id] = new TargetRuntime(target, position++);
        }

        foreach (var runtime in _targets.Values.Where(r => r.Target.Parent is not null))
        {
            runtime.Parent = _targets[runtime.Target.Parent!];
            runtime.Parent.Children.Add(runtime);
        }

        _checks = _checkFactory(context);
        return Result.Success();
    }

    // ------------------------------------------------------------------ inventory

    /// <inheritdoc />
    public override ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct) => ValueTask.FromResult(Describe(_settings));

    /// <summary>The complete inventory of a settings: the server and one device per target (PING-U-002).</summary>
    internal static InventorySnapshot Describe(PingSettings settings)
    {
        var server = new InventoryServerItem(ServerNativeId, null, "ping.server", TypeVersion, "Network checks", new Dictionary<string, WpValue>());
        var devices = settings.Targets.Select(t => new InventoryDeviceItem(t.Id, ServerNativeId, null, t.TypeId, TypeVersion, t.Name, Attributes(t), [], []))
            .ToList();
        return new InventorySnapshot([server], devices, true);
    }

    private static Dictionary<string, WpValue> Attributes(PingTarget target)
    {
        var attributes = new Dictionary<string, WpValue>(StringComparer.Ordinal)
        {
            ["address"] = WpValue.String(target.Address),
            ["kind"] = WpValue.String(target.Kind.ToString().ToLowerInvariant()),
        };
        if (target.Port is { } port)
        {
            attributes["port"] = WpValue.Int(port);
        }

        if (target.Parent is { } parent)
        {
            attributes["dependsOn"] = WpValue.String(parent);
        }

        return attributes;
    }

    /// <summary>A stable hash of what the inventory depends on; a change since the last run means the settings changed.</summary>
    internal static string InventoryHash(PingSettings settings)
    {
        var text = new StringBuilder();
        foreach (var t in settings.Targets)
        {
            text.Append(t.Id).Append('\u001f').Append(t.TypeId).Append('\u001f').Append(t.Name).Append('\u001f').Append(t.Address)
                .Append('\u001f').Append(t.Port?.ToString(CultureInfo.InvariantCulture)).Append('\u001f').Append(t.Parent).Append('\u001e');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    // ------------------------------------------------------------------ lifecycle

    /// <inheritdoc />
    protected override async ValueTask ConnectOnceAsync(CancellationToken ct)
    {
        Context.Sink.ReportServerHealth(ServerNativeId, Connectivity.Online);
        await ReportInventoryIfChangedAsync(ct).ConfigureAwait(false);
        if (_jobs.Count > 0)
        {
            return;
        }

        _runCts = CancellationTokenSource.CreateLinkedTokenSource(Context.Stopping);
        var targets = _settings.Targets;
        if (Logger.IsEnabled(LogLevel.Information))
        {
            var icmp = targets.Count(t => t.Kind == CheckKind.Icmp);
            var tcp = targets.Count(t => t.Kind == CheckKind.Tcp);
            PingLog.Started(Logger, targets.Count, icmp, tcp, targets.Count - icmp - tcp);
        }

        foreach (var group in _targets.Values.GroupBy(t => t.Target.Interval).OrderBy(g => g.Key))
        {
            var members = group.ToArray();
            var interval = group.Key;
            _jobs.Add(Context.Scheduler.SchedulePolling(JobName(interval), interval, token => StartRoundAsync(members, interval, token),
                new PollingOptions(Jitter: 0, RunWhenDisconnected: true)));
        }

        Context.Metrics.SetGauge("targets_down", 0);
        Context.Metrics.SetGauge("rounds_skipped", 0);
    }

    /// <inheritdoc />
    protected override async ValueTask RunConnectedAsync(CancellationToken ct) =>
        await Task.Delay(Timeout.InfiniteTimeSpan, Context.Time, ct).ConfigureAwait(false);

    /// <inheritdoc />
    protected override async ValueTask DisconnectAsync(CancellationToken ct)
    {
        foreach (var job in _jobs)
        {
            job.Dispose();
        }

        _jobs.Clear();
        if (_runCts is not null)
        {
            await _runCts.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            await Task.WhenAll(_inFlight.Keys).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopping: in-flight checks were cancelled.
        }

        (_checks?.Http as IDisposable)?.Dispose();
        _runCts?.Dispose();
        _runCts = null;
    }

    private async ValueTask ReportInventoryIfChangedAsync(CancellationToken ct)
    {
        var hash = InventoryHash(_settings);
        var stored = await Context.Store.GetAsync(InventoryHashKey, ct).ConfigureAwait(false);
        var storedHash = stored is null ? null : Encoding.UTF8.GetString(stored);
        if (storedHash == hash)
        {
            return;
        }

        if (storedHash is not null)
        {
            Context.Sink.ReportInventoryChanged(Describe(_settings));
        }

        await Context.Store.SetAsync(InventoryHashKey, Encoding.UTF8.GetBytes(hash), ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ scheduling

    /// <summary>The polling job name of an interval, e.g. <c>interval-PT30S</c>.</summary>
    internal static string JobName(TimeSpan interval) => "interval-" + PingSettingsParser.Iso(interval);

    /// <summary>The start offset of target <paramref name="index"/> of <paramref name="count"/> within a round (spread evenly).</summary>
    internal static TimeSpan Offset(int index, int count, TimeSpan interval) =>
        count <= 1 ? TimeSpan.Zero : TimeSpan.FromTicks(interval.Ticks / count * index);

    private ValueTask StartRoundAsync(TargetRuntime[] members, TimeSpan interval, CancellationToken ct)
    {
        var token = _runCts?.Token ?? ct;
        for (var i = 0; i < members.Length; i++)
        {
            Track(RunScheduledAsync(members[i], Offset(i, members.Length, interval), token));
        }

        return ValueTask.CompletedTask;
    }

    private void Track(Task task)
    {
        _inFlight[task] = 0;
        _ = task.ContinueWith(t => _inFlight.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task RunScheduledAsync(TargetRuntime runtime, TimeSpan offset, CancellationToken ct)
    {
        try
        {
            if (offset > TimeSpan.Zero)
            {
                await Task.Delay(offset, Context.Time, ct).ConfigureAwait(false);
            }

            if (SwitchedOff(runtime))
            {
                ReportAlive(runtime.Target.Interval);
                return;
            }

            if (!runtime.TryEnter())
            {
                var skipped = Interlocked.Increment(ref _skipped);
                if (runtime.Skipped())
                {
                    PingLog.RoundSkipped(Logger, runtime.Target.Id);
                }
                else
                {
                    PingLog.RoundSkippedAgain(Logger, runtime.Target.Id);
                }

                Context.Metrics.SetGauge("rounds_skipped", skipped);
                return;
            }

            if (runtime.OnTime())
            {
                PingLog.OnTimeAgain(Logger, runtime.Target.Id);
            }

            try
            {
                var result = await RunCheckAsync(runtime.Target, CommandPriority.Background, ct).ConfigureAwait(false);
                Process(runtime, result);

                // Whatever it found, the connector works; the next check of a target can be an hour away.
                ReportAlive(runtime.Target.Interval);
            }
            finally
            {
                runtime.Exit();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    private async ValueTask<CheckResult> RunCheckAsync(PingTarget target, CommandPriority priority, CancellationToken ct)
    {
        var check = _checks.For(target.Kind);
        TraceRequest(target);
        var result = await Context.Gate.RunAsync(priority, c => SafeRunAsync(check, target, c), ct).ConfigureAwait(false);
        TraceResponse(target, result);
        Context.Metrics.CountRequest("check." + Kind(target), result.Success, TimeSpan.FromMilliseconds(result.ElapsedMs));
        return result;
    }

    // ------------------------------------------------------------------ protocol trace (INT §10): never a header or a secret

    private void TraceRequest(PingTarget target)
    {
        if (!Logger.IsEnabled(LogLevel.Trace))
        {
            return;
        }

        var what = target.Kind switch
        {
            CheckKind.Icmp => string.Create(CultureInfo.InvariantCulture, $"ICMP echo {target.Address}, {target.Samples} x 32 bytes"),
            CheckKind.Tcp => string.Create(CultureInfo.InvariantCulture, $"TCP connect {target.Address}:{target.Port}, 0 bytes"),
            _ => $"HTTP {target.Http?.Method ?? "GET"} {Shown(target.Address)}, 0 bytes",
        };
        Logger.LogProtocolTrace(true, "SENT", what);
    }

    private void TraceResponse(PingTarget target, CheckResult result)
    {
        if (!Logger.IsEnabled(LogLevel.Trace))
        {
            return;
        }

        var address = target.Kind == CheckKind.Http ? Shown(target.Address) : target.Address;
        var line = string.Create(CultureInfo.InvariantCulture, $"{Kind(target)} {address}: {(result.Success ? "ok" : result.Error ?? "failed")}, {result.ElapsedMs:0} ms")
            + (result.StatusCode is { } status ? string.Create(CultureInfo.InvariantCulture, $", status {status}") : string.Empty)
            + (result.Excerpt is { } excerpt ? ", " + excerpt : string.Empty);
        Logger.LogProtocolTrace(true, "RECEIVED", line);
    }

    /// <summary>A URL without user information and query: either may carry a credential.</summary>
    private static string Shown(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped) : "(invalid URL)";

    /// <summary>Runs a check; an unexpected exception (e.g. an invalid TLS pin) is a failed round, never a broken schedule.</summary>
    private static async ValueTask<CheckResult> SafeRunAsync(ITargetCheck check, PingTarget target, CancellationToken ct)
    {
        try
        {
            return await check.RunAsync(target, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return CheckResult.Failed(CheckResult.InternalError, 0);
        }
    }

    private static string Kind(PingTarget target) => target.Kind.ToString().ToLowerInvariant();

    /// <summary>
    /// Whether the device of a target is switched off (INT §7.2): it is not contacted. Its last state does not count any more, so that
    /// what depends on it is not masked for ever, and that it is reported anew when it is switched on again.
    /// </summary>
    private bool SwitchedOff(TargetRuntime runtime)
    {
        if (!Context.Devices.Disabled.Contains(runtime.Key))
        {
            return false;
        }

        lock (_stateLock)
        {
            if (runtime.Evaluator.Reported.Status == TargetStatus.Down)
            {
                Context.Metrics.SetGauge("targets_down", --_down);
            }

            runtime.Forget();
            foreach (var child in runtime.Children)
            {
                UpdateEffective(child);
            }
        }

        return true;
    }

    // ------------------------------------------------------------------ evaluation and reports

    private void Process(TargetRuntime runtime, CheckResult result)
    {
        var target = runtime.Target;
        if (Logger.IsEnabled(LogLevel.Debug))
        {
            var kind = Kind(target);
            PingLog.Round(Logger, target.Id, kind, result.Success ? "ok" : result.Error ?? "failed", result.ElapsedMs);
        }

        lock (_stateLock)
        {
            Interlocked.Increment(ref _checksRun);
            _checkMsTotal += result.ElapsedMs;
            runtime.Last = result;
            runtime.Evaluator.Apply(TargetEvaluator.Classify(target, result));
            ReportMeasures(runtime, result);
            UpdateEffective(runtime);
            if (result.CertificateDays is { } days && runtime.Evaluator.CertificateWarningDue(days, Context.Time.GetUtcNow()))
            {
                Context.Sink.ReportEvent(runtime.Key, target.Capability + ".certificateExpiring",
                    new Dictionary<string, WpValue> { ["days"] = WpValue.Int(days) });
            }
        }
    }

    private void ReportMeasures(TargetRuntime runtime, CheckResult result)
    {
        var key = runtime.Key;
        var capability = runtime.Target.Capability;
        switch (runtime.Target.Kind)
        {
            case CheckKind.Icmp:
                if (result.TimeMs is { } rtt)
                {
                    Context.Sink.ReportProperty(key, capability + ".rtt", Decimal(rtt));
                }

                if (result.LossPercent is { } loss)
                {
                    Context.Sink.ReportProperty(key, capability + ".packetLoss", Decimal(loss));
                }

                break;
            case CheckKind.Tcp:
                if (result.TimeMs is { } connect)
                {
                    Context.Sink.ReportProperty(key, capability + ".connectTime", Decimal(connect));
                }

                break;
            default:
                if (result.TimeMs is { } response)
                {
                    Context.Sink.ReportProperty(key, capability + ".responseTime", Decimal(response));
                }

                if (result.StatusCode is { } status)
                {
                    Context.Sink.ReportProperty(key, capability + ".statusCode", WpValue.Int(status));
                }

                if (result.ContentMatched is { } matched)
                {
                    Context.Sink.ReportProperty(key, capability + ".contentMatched", WpValue.Bool(matched));
                }

                if (result.CertificateDays is { } days)
                {
                    Context.Sink.ReportProperty(key, capability + ".certificateExpiresInDays", WpValue.Int(days));
                }

                Context.Sink.ReportProperty(key, capability + ".lastError", WpValue.String(result.Error ?? string.Empty));
                break;
        }
    }

    private static WpValue Decimal(double value) => WpValue.Decimal(Math.Round((decimal)value, 1));

    /// <summary>Recomputes the effective state of a target and its dependants; reports only transitions.</summary>
    private void UpdateEffective(TargetRuntime root)
    {
        var pending = new Stack<TargetRuntime>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var runtime = pending.Pop();
            var next = runtime.Evaluator.Effective(runtime.ParentDown());
            var previous = runtime.Evaluator.Reported;
            if (next != previous && !Waits(runtime, previous, next, ownRound: runtime == root))
            {
                runtime.Evaluator.Reported = next;
                ReportTransition(runtime, previous, next);
            }

            foreach (var child in runtime.Children)
            {
                pending.Push(child);
            }
        }
    }

    /// <summary>
    /// The targets behind a switch are not checked at the same moment as it. One that seems down waits while the switch fails too, until it is
    /// decided whether the switch is down; and after the switch came back, until its own checks say something: each would raise an alarm otherwise.
    /// </summary>
    private static bool Waits(TargetRuntime runtime, EffectiveState previous, EffectiveState next, bool ownRound) =>
        next.Status == TargetStatus.Down
        && (previous.ParentDown ? !ownRound || !runtime.Evaluator.Failing : previous.Status != TargetStatus.Down && runtime.ParentFailing());

    private void ReportTransition(TargetRuntime runtime, EffectiveState previous, EffectiveState next)
    {
        var key = runtime.Key;
        var capability = runtime.Target.Capability;
        if (Logger.IsEnabled(LogLevel.Information))
        {
            var from = Describe(previous);
            var to = Describe(next);
            PingLog.StateChanged(Logger, runtime.Target.Id, from, to);
        }

        ReportState(runtime, next);
        foreach (var name in TargetEvaluator.TransitionEvents(previous, next))
        {
            Context.Sink.ReportEvent(key, capability + "." + name);
        }

        _down += (next.Status == TargetStatus.Down ? 1 : 0) - (previous.Status == TargetStatus.Down ? 1 : 0);
        Context.Metrics.SetGauge("targets_down", _down);
    }

    private void ReportState(TargetRuntime runtime, EffectiveState state)
    {
        Context.Sink.ReportProperty(runtime.Key, runtime.Target.Capability + ".status", WpValue.Enum(state.Code));
        Context.Sink.ReportDeviceHealth(runtime.Key, TargetEvaluator.Health(state.Status), null,
            state.ParentDown ? TargetEvaluator.ParentDownReason : null);
    }

    private static string Describe(EffectiveState state) => state.ParentDown ? state.Code + " (" + TargetEvaluator.ParentDownReason + ")" : state.Code;

    // ------------------------------------------------------------------ refresh and commands

    /// <inheritdoc />
    public async ValueTask RefreshAsync(RefreshScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.IncludeServers)
        {
            Context.Sink.ReportServerHealth(ServerNativeId, Connectivity.Online);
        }

        if (scope.Devices is null)
        {
            lock (_stateLock)
            {
                foreach (var runtime in _targets.Values)
                {
                    ReportState(runtime, runtime.Evaluator.Reported);
                }
            }

            return;
        }

        var checks = scope.Devices.Where(d => d.Key.ServerNativeId == ServerNativeId && _targets.ContainsKey(d.Key.NativeId))
            .Select(d => CheckNowAsync(_targets[d.Key.NativeId], CommandPriority.Normal, ct).AsTask());
        await Task.WhenAll(checks).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectorCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Command != RefreshCommand)
        {
            return ConnectorCommandResult.NotSupported();
        }

        if (!_targets.TryGetValue(command.Target.Key.NativeId, out var runtime))
        {
            return ConnectorCommandResult.Failed(FailureCategory.InvalidState, ConnectorMessage.Of(PingMessages.TargetUnknown, ("targetId", command.Target.Key.NativeId)));
        }

        await CheckNowAsync(runtime, command.Priority, ct).ConfigureAwait(false);
        return ConnectorCommandResult.Succeeded();
    }

    /// <summary>Runs an immediate check of a target; a check already running for it counts as the immediate check.</summary>
    private async ValueTask CheckNowAsync(TargetRuntime runtime, CommandPriority priority, CancellationToken ct)
    {
        if (SwitchedOff(runtime) || !runtime.TryEnter())
        {
            return;
        }

        try
        {
            var result = await RunCheckAsync(runtime.Target, priority, ct).ConfigureAwait(false);
            Process(runtime, result);
        }
        finally
        {
            runtime.Exit();
        }
    }

    // ------------------------------------------------------------------ connection test

    /// <inheritdoc />
    public override async ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct)
    {
        var steps = new Dictionary<string, string>(StringComparer.Ordinal);
        var tested = _settings.Targets.Take(TestTargetLimit).ToList();
        var resolution = await TestResolutionAsync(tested, ct).ConfigureAwait(false);
        steps["step.resolution"] = resolution;
        if (tested.Any(t => t.Kind == CheckKind.Icmp))
        {
            var reply = await _checks.Echo.SendAsync(System.Net.IPAddress.Loopback, TimeSpan.FromSeconds(1), null, ct).ConfigureAwait(false);
            if (reply.NotPermitted)
            {
                PingLog.IcmpNotPermitted(Logger, "unprivileged ICMP socket and ping utility both unavailable");
                return ConnectionTestResult.Failed(FailureCategory.RefusedBySystem, ConnectorMessage.Of(PingMessages.IcmpNotPermitted));
            }

            steps["step.icmp"] = "permitted";
        }

        var reachable = 0;
        foreach (var target in tested)
        {
            var result = await SafeRunAsync(_checks.For(target.Kind), target, ct).ConfigureAwait(false);
            if (result.Error == IcmpCheck.NotPermittedError)
            {
                return ConnectionTestResult.Failed(FailureCategory.RefusedBySystem, ConnectorMessage.Of(PingMessages.IcmpNotPermitted));
            }

            reachable += result.Success ? 1 : 0;
            steps["target." + target.Id] = result.Success
                ? string.Create(CultureInfo.InvariantCulture, $"reachable in {Math.Round(result.TimeMs ?? result.ElapsedMs)} ms")
                : "warning: unreachable (" + (result.Error ?? "failed") + ")";
        }

        var message = ConnectorMessage.Of(PingMessages.TestSummary, ("tested", tested.Count), ("reachable", reachable),
            ("unreachable", tested.Count - reachable), ("targets", _settings.Targets.Count));
        var identity = new ServerIdentity("Network checks", typeof(PingConnector).Assembly.GetName().Version?.ToString(), null, steps);
        return new ConnectionTestResult(true, null, message, identity);
    }

    private async ValueTask<string> TestResolutionAsync(IReadOnlyList<PingTarget> targets, CancellationToken ct)
    {
        var failed = new List<string>();
        foreach (var target in targets)
        {
            var host = target.Kind == CheckKind.Http ? new Uri(target.Address).IdnHost : target.Address;
            if (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out _))
            {
                continue;
            }

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(target.Timeout);
                await _checks.Resolver.ResolveAsync(host, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                failed.Add(target.Id);
            }
        }

        return failed.Count == 0 ? "ok" : "warning: not resolved (" + string.Join(", ", failed) + ")";
    }

    // ------------------------------------------------------------------ diagnostics support

    internal async ValueTask<CheckResult?> CheckOnceAsync(string targetId, CancellationToken ct) =>
        _targets.TryGetValue(targetId, out var runtime)
            ? await RunCheckAsync(runtime.Target, CommandPriority.Normal, ct).ConfigureAwait(false)
            : null;

    internal PingTarget? FindTarget(string targetId) => _targets.TryGetValue(targetId, out var runtime) ? runtime.Target : null;

    internal PingCheckSet Checks => _checks;

    internal PingSummary Summary()
    {
        lock (_stateLock)
        {
            var states = _targets.Values.Select(t => t.Evaluator.Reported.Status).ToList();
            var checks = Interlocked.Read(ref _checksRun);
            return new PingSummary(states.Count(s => s == TargetStatus.Up), states.Count(s => s == TargetStatus.Degraded),
                states.Count(s => s == TargetStatus.Down), states.Count(s => s == TargetStatus.Unknown), SkippedRounds,
                checks == 0 ? 0 : Math.Round(_checkMsTotal / checks, 1));
        }
    }
}

/// <summary>Counts by status, skipped rounds and average check duration (diagnostics <c>summary</c>).</summary>
internal sealed record PingSummary(int Up, int Degraded, int Down, int Unknown, long SkippedRounds, double AverageCheckMs);
