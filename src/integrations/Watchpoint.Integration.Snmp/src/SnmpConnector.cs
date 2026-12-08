using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OctetString = Lextm.SharpSnmpLib.OctetString;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Sdk;
using Watchpoint.Integration.Snmp.Commands;
using Watchpoint.Integration.Snmp.Mib;
using Watchpoint.Integration.Snmp.Polling;
using Watchpoint.Integration.Snmp.Profiles;
using Watchpoint.Integration.Snmp.Transport;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Snmp;

/// <summary>
/// SNMP connector (spec C-SNMP): every configured agent becomes a server; device profiles map its scalars and table rows to
/// devices and properties, polled on a schedule; profile commands become SET requests.
/// </summary>
[Connector("snmp.agent")]
public sealed partial class SnmpConnector : ConnectorBase, IStateRefresh, ICommandExecutor
{
    internal const string InventoryHashKey = "inventory.hash";
    internal const string TypeVersion = "1.0.0";
    internal const string ProfileUnknownCode = "snmp.settings.profile_unknown";
    internal const string UnreachableReason = "agentUnreachable";
    internal const string ConfigErrorFault = "configError";
    internal const int TestAgentLimit = 5;

    /// <summary>How long inventory changes are gathered before one report (as C-MQTT §6.1).</summary>
    internal static readonly TimeSpan InventoryDebounce = TimeSpan.FromSeconds(2);

    private readonly Func<IConnectorContext, ISnmpClient> _clientFactory;
    private readonly List<IDisposable> _jobs = [];
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();
    private readonly Lock _stateLock = new();
    private SnmpSettings _settings = SnmpSettings.Empty;
    private MibRepository _mibs = null!;
    private IReadOnlyList<MibImportResult> _imports = [];
    private Dictionary<string, DeviceProfile> _profiles = new(StringComparer.Ordinal);
    private Dictionary<string, AgentRuntime> _agents = new(StringComparer.Ordinal);
    private ISnmpClient _client = null!;
    private CancellationTokenSource? _runCts;
    private int _inventoryPending;
    private long _skipped;

    /// <summary>Creates a connector that talks to agents over UDP.</summary>
    public SnmpConnector()
        : this(context => new UdpSnmpClient(context.Time))
    {
    }

    internal SnmpConnector(Func<IConnectorContext, ISnmpClient> clientFactory) => _clientFactory = clientFactory;

    internal SnmpSettings Settings => _settings;

    internal MibRepository Mibs => _mibs;

    internal IReadOnlyList<MibImportResult> Imports => _imports;

    internal IReadOnlyDictionary<string, DeviceProfile> Profiles => _profiles;

    internal IReadOnlyDictionary<string, AgentRuntime> Agents => _agents;

    internal ISnmpClient Client => _client;

    internal long SkippedPolls => Interlocked.Read(ref _skipped);

    /// <inheritdoc />
    public override async ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
    {
        var result = await base.InitializeAsync(context, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return result;
        }

        var parsed = SnmpSettingsParser.Parse(context.Settings);
        if (!parsed.IsSuccess)
        {
            return Result.Failure(parsed.Error);
        }

        _settings = parsed.Value;
        _mibs = MibRepository.Create(_settings.Mibs.Select(m => m.Text), out _imports);
        var errors = new List<FieldError>();
        _profiles = ProfileLoader.Load(_mibs, _settings.SiteProfiles, errors);
        for (var i = 0; i < _settings.Agents.Count; i++)
        {
            var agent = _settings.Agents[i];
            for (var j = 0; j < agent.Profiles.Count; j++)
            {
                if (!_profiles.ContainsKey(agent.Profiles[j]))
                {
                    errors.Add(FieldError.Create($"/agents/{i}/profiles/{j}", ErrorCode.FromTrusted(ProfileUnknownCode), ("profile", agent.Profiles[j])));
                }
            }
        }

        if (errors.Count > 0)
        {
            return Result.Failure(CommonErrors.ValidationFailed(errors));
        }

        _client = _clientFactory(context);
        _agents = new Dictionary<string, AgentRuntime>(StringComparer.Ordinal);
        var position = 0;
        foreach (var agent in _settings.Agents)
        {
            var runtime = new AgentRuntime(agent, position++, [.. agent.Profiles.Select(p => _profiles[p])], _mibs);
            await CreateSessionAsync(runtime, ct).ConfigureAwait(false);
            if (await context.Store.GetAsync(AgentRuntime.StoreKey(agent.Id), ct).ConfigureAwait(false) is { } stored)
            {
                runtime.Restore(stored);
            }

            _agents[agent.Id] = runtime;
        }

        return Result.Success();
    }

    private async ValueTask CreateSessionAsync(AgentRuntime runtime, CancellationToken ct)
    {
        var agent = runtime.Agent;
        var set = _settings.Credentials(agent.Credentials) ?? SnmpSettings.DefaultCredentials;
        if (agent.Version != SnmpVersionCode.V3)
        {
            if (await SecretAsync(set.CommunitySecret, ct).ConfigureAwait(false) is not { } community)
            {
                runtime.ConfigError = set.CommunitySecret;
                return;
            }

            runtime.Session = new AgentSession(agent, new OctetString(community), null, null, null);
        }
        else
        {
            var auth = set.Auth == AuthProtocol.None ? null : await SecretAsync(set.AuthSecret, ct).ConfigureAwait(false);
            var priv = set.Priv == PrivProtocol.None ? null : await SecretAsync(set.PrivSecret, ct).ConfigureAwait(false);
            if (set.Auth != AuthProtocol.None && auth is null)
            {
                runtime.ConfigError = set.AuthSecret;
                return;
            }

            if (set.Priv != PrivProtocol.None && priv is null)
            {
                runtime.ConfigError = set.PrivSecret;
                return;
            }

            var privacy = AgentSessions.Privacy(set.Auth, auth, set.Priv, priv);
            runtime.Session = new AgentSession(agent, null, new OctetString(set.User ?? string.Empty),
                set.ContextName is null ? null : new OctetString(set.ContextName), privacy);
        }

        runtime.Poller = new AgentPoller(_client, runtime.Session, runtime.Profiles, Context.Time);
    }

    private async ValueTask<string?> SecretAsync(string fieldId, CancellationToken ct)
    {
        using var secret = await Context.Secrets.GetAsync(fieldId, ct).ConfigureAwait(false);
        return secret?.UseAsString(value => value);
    }

    // ------------------------------------------------------------------ inventory

    /// <inheritdoc />
    public override ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct) => ValueTask.FromResult(Describe());

    /// <summary>
    /// The complete inventory: one server per agent, each with its implicit <c>agent</c> device and the devices last discovered by its
    /// profiles (persisted, so they are known before the first poll).
    /// </summary>
    internal InventorySnapshot Describe()
    {
        var servers = new List<InventoryServerItem>();
        var devices = new List<InventoryDeviceItem>();
        lock (_stateLock)
        {
            foreach (var runtime in _agents.Values)
            {
                var agent = runtime.Agent;
                var attributes = new Dictionary<string, WpValue>(StringComparer.Ordinal)
                {
                    ["address"] = WpValue.String(agent.Address),
                    ["port"] = WpValue.Int(agent.Port),
                    ["version"] = WpValue.String(SnmpSettingsParser.VersionText(agent.Version)),
                };
                foreach (var (name, value) in runtime.ServerAttributes)
                {
                    attributes[name] = Attribute(ProfileLoader.AgentType, name, value);
                }

                servers.Add(new InventoryServerItem(agent.Id, null, ProfileLoader.AgentType, TypeVersion, agent.Name, attributes));
                devices.Add(new InventoryDeviceItem(ProfileLoader.AgentDeviceId, agent.Id, null, ProfileLoader.AgentDeviceType, TypeVersion, agent.Name,
                    new Dictionary<string, WpValue>(), [], []));
                foreach (var device in runtime.Devices.Values)
                {
                    var deviceAttributes = device.Attributes.ToDictionary(a => a.Key, a => Attribute(device.Type, a.Key, a.Value), StringComparer.Ordinal);
                    devices.Add(new InventoryDeviceItem(device.NativeId, agent.Id, null, device.Type, TypeVersion, device.Name, deviceAttributes, [], []));
                }
            }
        }

        return new InventorySnapshot(servers, devices, true);
    }

    /// <summary>Types an attribute value as its type's schema says: numbers for <c>integer</c>/<c>number</c> attributes, text otherwise.</summary>
    private static WpValue Attribute(string type, string name, string value) =>
        SnmpCatalog.Default.Types.TryGetValue(type, out var t) && t.NumericAttributes.Contains(name)
            && decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
            ? number == decimal.Truncate(number) && number is >= long.MinValue and <= long.MaxValue ? WpValue.Int((long)number) : WpValue.Decimal(number)
            : WpValue.String(value);

    /// <summary>A stable hash of the inventory; a change since the last run means the settings or the agents changed.</summary>
    internal static string InventoryHash(InventorySnapshot snapshot)
    {
        var text = new StringBuilder();
        foreach (var server in snapshot.Servers)
        {
            text.Append('S').Append(server.NativeId).Append('\u001f').Append(server.VendorName);
            Append(server.VendorAttributes);
        }

        foreach (var device in snapshot.Devices)
        {
            text.Append('D').Append(device.ServerNativeId).Append('\u001f').Append(device.NativeId).Append('\u001f').Append(device.TypeId)
                .Append('\u001f').Append(device.VendorName);
            Append(device.VendorAttributes);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));

        void Append(IReadOnlyDictionary<string, WpValue> attributes)
        {
            foreach (var (name, value) in attributes.OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                text.Append('\u001f').Append(name).Append('=').Append(value.ToString());
            }

            text.Append('\u001e');
        }
    }

    private async ValueTask ReportInventoryIfChangedAsync(CancellationToken ct)
    {
        var snapshot = Describe();
        var hash = InventoryHash(snapshot);
        var stored = await Context.Store.GetAsync(InventoryHashKey, ct).ConfigureAwait(false);
        var storedHash = stored is null ? null : Encoding.UTF8.GetString(stored);
        if (storedHash == hash)
        {
            return;
        }

        if (storedHash is not null)
        {
            Context.Sink.ReportInventoryChanged(snapshot);
        }

        await Context.Store.SetAsync(InventoryHashKey, Encoding.UTF8.GetBytes(hash), ct).ConfigureAwait(false);
    }

    /// <summary>Gathers inventory changes for <see cref="InventoryDebounce"/>, then reports the complete inventory once and persists it.</summary>
    private void InventoryChanged(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _inventoryPending, 1) == 0)
        {
            Track(FlushInventoryAsync(ct));
        }
    }

    private async Task FlushInventoryAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(InventoryDebounce, Context.Time, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopping: what changed is reported again from the next run's polls.
        }

        Volatile.Write(ref _inventoryPending, 0);
        var snapshot = Describe();
        Context.Sink.ReportInventoryChanged(snapshot);
        List<(string Key, byte[] Value)> dirty;
        lock (_stateLock)
        {
            dirty = [.. _agents.Values.Where(r => r.Dirty).Select(r => (AgentRuntime.StoreKey(r.Agent.Id), r.Serialize()))];
            foreach (var runtime in _agents.Values)
            {
                runtime.Dirty = false;
            }
        }

        foreach (var (key, value) in dirty)
        {
            await Context.Store.SetAsync(key, value, CancellationToken.None).ConfigureAwait(false);
        }

        await Context.Store.SetAsync(InventoryHashKey, Encoding.UTF8.GetBytes(InventoryHash(snapshot)), CancellationToken.None).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ lifecycle

    /// <inheritdoc />
    protected override async ValueTask ConnectOnceAsync(CancellationToken ct)
    {
        await ReportInventoryIfChangedAsync(ct).ConfigureAwait(false);
        if (_jobs.Count > 0)
        {
            return;
        }

        _runCts = CancellationTokenSource.CreateLinkedTokenSource(Context.Stopping);
        foreach (var import in _imports)
        {
            foreach (var module in import.Modules)
            {
                SnmpLog.MibImported(Logger, module, import.Objects, import.Problems.Count);
            }
        }

        foreach (var runtime in _agents.Values.Where(r => r.ConfigError is not null))
        {
            SetState(runtime, AgentState.ConfigError, runtime.ConfigError);
        }

        Context.Devices.Changed += OnDevicesChanged;
        foreach (var group in _agents.Values.Where(r => r.Poller is not null).GroupBy(r => r.Agent.Interval).OrderBy(g => g.Key))
        {
            var members = group.ToArray();
            var interval = group.Key;
            _jobs.Add(Context.Scheduler.SchedulePolling(JobName(interval), interval, token => StartRoundAsync(members, interval, token),
                new PollingOptions(Jitter: 0, RunWhenDisconnected: true)));
        }

        Context.Metrics.SetGauge("polls_skipped", 0);
        SnmpLog.Started(Logger, _agents.Count, _profiles.Count,
            _settings.Traps.Enabled ? _settings.Traps.Port.ToString(CultureInfo.InvariantCulture) : "off");
    }

    /// <inheritdoc />
    protected override async ValueTask RunConnectedAsync(CancellationToken ct) =>
        await Task.Delay(Timeout.InfiniteTimeSpan, Context.Time, ct).ConfigureAwait(false);

    /// <inheritdoc />
    protected override async ValueTask DisconnectAsync(CancellationToken ct)
    {
        Context.Devices.Changed -= OnDevicesChanged;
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
            // Stopping: in-flight polls were cancelled.
        }

        _runCts?.Dispose();
        _runCts = null;
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        if (_client is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Newly imported devices learn their agent's current reachability (health is otherwise reported on transitions only).</summary>
    private void OnDevicesChanged(object? sender, DeviceMapChangedEventArgs e)
    {
        lock (_stateLock)
        {
            foreach (var handle in e.Added)
            {
                if (_agents.TryGetValue(handle.Key.ServerNativeId, out var runtime) && runtime.State != AgentState.Unknown)
                {
                    ReportDeviceHealth(runtime, handle.Key);
                }
            }
        }
    }

    // ------------------------------------------------------------------ scheduling

    /// <summary>The polling job name of an interval, e.g. <c>interval-PT1M</c>.</summary>
    internal static string JobName(TimeSpan interval) => "interval-" + JsonFields.Iso(interval);

    /// <summary>The start offset of agent <paramref name="index"/> of <paramref name="count"/> within a round (spread evenly).</summary>
    internal static TimeSpan Offset(int index, int count, TimeSpan interval) =>
        count <= 1 ? TimeSpan.Zero : TimeSpan.FromTicks(interval.Ticks / count * index);

    private ValueTask StartRoundAsync(AgentRuntime[] members, TimeSpan interval, CancellationToken ct)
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

    private async Task RunScheduledAsync(AgentRuntime runtime, TimeSpan offset, CancellationToken ct)
    {
        try
        {
            if (offset > TimeSpan.Zero)
            {
                await Task.Delay(offset, Context.Time, ct).ConfigureAwait(false);
            }

            await PollNowAsync(runtime, CommandPriority.Background, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    /// <summary>Polls an agent and reports what it means; a poll already running for it counts as this poll.</summary>
    internal async ValueTask PollNowAsync(AgentRuntime runtime, CommandPriority priority, CancellationToken ct)
    {
        if (runtime.Poller is not { } poller)
        {
            return;
        }

        if (!runtime.TryEnter())
        {
            var skipped = Interlocked.Increment(ref _skipped);
            SnmpLog.PollSkipped(Logger, runtime.Agent.Id);
            Context.Metrics.SetGauge("polls_skipped", skipped);
            return;
        }

        try
        {
            var started = Context.Time.GetTimestamp();
            PollResult? result = null;
            SnmpRequestException? failure = null;
            try
            {
                result = await Context.Gate.RunAsync(priority, poller.PollAsync, ct).ConfigureAwait(false);
            }
            catch (SnmpRequestException ex)
            {
                failure = ex;
            }

            var elapsed = Context.Time.GetElapsedTime(started);
            Context.Metrics.CountRequest("poll", result is not null, elapsed);
            if (result is not null)
            {
                Process(runtime, result, elapsed, ct);
            }
            else
            {
                Fail(runtime, failure!);
            }
        }
        finally
        {
            runtime.Exit();
        }
    }

    // ------------------------------------------------------------------ reports

    private void Process(AgentRuntime runtime, PollResult result, TimeSpan elapsed, CancellationToken ct)
    {
        var agent = runtime.Agent;
        var now = Context.Time.GetUtcNow();
        bool changed;
        AgentObservation observation;
        lock (_stateLock)
        {
            observation = runtime.Mapper.Map(result, now);
            changed = runtime.Apply(observation);
            runtime.Polls++;
            runtime.LastPollAt = now;
            runtime.LastPollDuration = elapsed;
            runtime.LastRequests = result.Requests;
            runtime.LastProblems = observation.Problems;
            SetState(runtime, AgentState.Online, null);
        }

        foreach (var update in observation.Properties)
        {
            Context.Sink.ReportProperty(new DeviceKey(agent.Id, update.Device ?? ProfileLoader.AgentDeviceId), update.Path, update.Value);
        }

        if (observation.Restarted)
        {
            Context.Sink.ReportEvent(new DeviceKey(agent.Id, ProfileLoader.AgentDeviceId), "snmp.restarted");
        }

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            foreach (var problem in observation.Problems)
            {
                SnmpLog.MappingProblem(Logger, agent.Id, problem);
            }
        }

        if (changed)
        {
            InventoryChanged(ct);
        }
    }

    private void Fail(AgentRuntime runtime, SnmpRequestException failure)
    {
        lock (_stateLock)
        {
            runtime.Failures++;
            runtime.LastError = failure.Message;
            SetState(runtime, failure.Failure == SnmpFailure.Authentication ? AgentState.AuthenticationFailed : AgentState.Unreachable, failure.Message);
        }
    }

    /// <summary>Records an agent's state and reports health on transitions: the server, its implicit device and every known device.</summary>
    private void SetState(AgentRuntime runtime, AgentState state, string? detail)
    {
        lock (_stateLock)
        {
            var previous = runtime.State;
            if (previous == state && runtime.StateDetail == detail)
            {
                return;
            }

            runtime.State = state;
            runtime.StateDetail = detail;
            var agent = runtime.Agent;
            switch (state)
            {
                case AgentState.Online:
                    if (previous is AgentState.Unreachable or AgentState.AuthenticationFailed)
                    {
                        SnmpLog.AgentOnline(Logger, agent.Id);
                    }

                    Context.Sink.ReportServerHealth(agent.Id, Connectivity.Online);
                    break;
                case AgentState.Unreachable:
                    if (previous != AgentState.Unreachable)
                    {
                        SnmpLog.AgentUnreachable(Logger, agent.Id, agent.Retries);
                    }

                    Context.Sink.ReportServerHealth(agent.Id, Connectivity.Offline, null, UnreachableReason);
                    break;
                case AgentState.AuthenticationFailed:
                    SnmpLog.AgentAuthenticationFailed(Logger, agent.Id, detail ?? string.Empty);
                    Context.Sink.ReportServerHealth(agent.Id, Connectivity.Degraded, [ConfigErrorFault], detail);
                    break;
                case AgentState.ConfigError:
                    Context.Sink.ReportServerHealth(agent.Id, Connectivity.Degraded, [ConfigErrorFault], "secret " + detail + " is not set");
                    break;
                default:
                    break;
            }

            if (previous != state)
            {
                ReportDeviceHealth(runtime, new DeviceKey(agent.Id, ProfileLoader.AgentDeviceId));
                foreach (var nativeId in runtime.Devices.Keys)
                {
                    ReportDeviceHealth(runtime, new DeviceKey(agent.Id, nativeId));
                }

                var offline = _agents.Values.Count(r => r.State is AgentState.Unreachable or AgentState.AuthenticationFailed or AgentState.ConfigError);
                Context.Metrics.SetGauge("agents_offline", offline);
            }
        }
    }

    private void ReportDeviceHealth(AgentRuntime runtime, DeviceKey key)
    {
        switch (runtime.State)
        {
            case AgentState.Online:
                Context.Sink.ReportDeviceHealth(key, Connectivity.Online);
                break;
            case AgentState.Unreachable:
                Context.Sink.ReportDeviceHealth(key, Connectivity.Unknown, null, UnreachableReason);
                break;
            case AgentState.AuthenticationFailed or AgentState.ConfigError:
                Context.Sink.ReportDeviceHealth(key, Connectivity.Unknown, null, ConfigErrorFault);
                break;
            default:
                break;
        }
    }

    // ------------------------------------------------------------------ refresh and commands

    /// <inheritdoc />
    public async ValueTask RefreshAsync(RefreshScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        IEnumerable<AgentRuntime> agents = scope.Devices is null
            ? _agents.Values
            : scope.Devices.Select(d => d.Key.ServerNativeId).Distinct(StringComparer.Ordinal)
                .Select(id => _agents.GetValueOrDefault(id)).OfType<AgentRuntime>();
        await Task.WhenAll(agents.Select(r => PollNowAsync(r, CommandPriority.Normal, ct).AsTask())).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectorCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        var key = command.Target.Key;
        if (!_agents.TryGetValue(key.ServerNativeId, out var runtime))
        {
            return ConnectorCommandResult.Failed(FailureCategory.InvalidState, ConnectorMessage.Of(SnmpMessages.DeviceUnknown, ("device", key.NativeId)));
        }

        (TableMapping Table, string Index)? row;
        lock (_stateLock)
        {
            row = runtime.RowOf(key.NativeId);
        }

        if (row is not { } found || !found.Table.Commands.TryGetValue(command.Command, out var sets))
        {
            return ConnectorCommandResult.NotSupported();
        }

        if (runtime.Session is not { } session)
        {
            return ConnectorCommandResult.Failed(FailureCategory.InvalidSettings, ConnectorMessage.Of(SnmpMessages.SecretMissing, ("secret", runtime.ConfigError)));
        }

        if (SetMapper.Build(sets, found.Index) is not { } varbinds)
        {
            return ConnectorCommandResult.Failed(FailureCategory.InternalError, ConnectorMessage.Of(SnmpMessages.SetFailed, ("status", "template"), ("index", 0)));
        }

        try
        {
            var response = await Context.Gate.RunAsync(command.Priority, c => _client.SendAsync(session, SnmpRequest.Set(varbinds), c), ct).ConfigureAwait(false);
            var result = SetMapper.Map(response);
            if (result.Outcome == CommandOutcome.Succeeded)
            {
                await ReadBackAsync(runtime, session, found.Table, found.Index, key, varbinds, command, ct).ConfigureAwait(false);
            }

            return result;
        }
        catch (SnmpRequestException ex)
        {
            return ex.Failure == SnmpFailure.Authentication
                ? ConnectorCommandResult.Failed(FailureCategory.AuthenticationFailed, ConnectorMessage.Of(SnmpMessages.AuthenticationFailed, ("agent", runtime.Agent.Id)))
                : ConnectorCommandResult.Failed(FailureCategory.Unreachable, ConnectorMessage.Of(SnmpMessages.AgentUnreachable, ("agent", runtime.Agent.Id)));
        }
    }

    /// <summary>Reads back the OIDs just set and reports the properties they map to (C-SNMP §6.4); a failed read-back is not an error.</summary>
    private async ValueTask ReadBackAsync(AgentRuntime runtime, AgentSession session, TableMapping table, string index, DeviceKey key,
        IReadOnlyList<SnmpVarbind> varbinds, ConnectorCommand command, CancellationToken ct)
    {
        SnmpResponse response;
        try
        {
            response = await Context.Gate.RunAsync(command.Priority, c => _client.SendAsync(session, SnmpRequest.Get(varbinds.Select(v => v.Oid)), c), ct)
                .ConfigureAwait(false);
        }
        catch (SnmpRequestException)
        {
            return;
        }

        if (response.ErrorStatus != SnmpErrorStatus.NoError)
        {
            return;
        }

        var now = Context.Time.GetUtcNow();
        foreach (var varbind in response.Varbinds.Where(v => !v.Value.IsException))
        {
            foreach (var column in table.Columns.Where(c => c.Property is not null && c.Oid + "." + index == varbind.Oid && c.Rate == RateKind.None))
            {
                if (SnmpCatalog.Default.Properties.TryGetValue(column.Property!, out var target)
                    && ValueMapper.ToProperty(column, target, varbind.Value, null, runtime.Mapper.Rates, key.NativeId + "|" + column.Property, now, out _) is { } value)
                {
                    Context.Sink.ReportProperty(key, column.Property!, value, causedByCommand: command.CommandId);
                }
            }
        }
    }

    // ------------------------------------------------------------------ connection test

    /// <inheritdoc />
    public override async ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct)
    {
        var steps = new Dictionary<string, string>(StringComparer.Ordinal);
        var tested = _agents.Values.Take(TestAgentLimit).ToList();
        var reachable = 0;
        string? identity = null;
        foreach (var runtime in tested)
        {
            var agent = runtime.Agent;
            var prefix = "agent." + agent.Id;
            if (runtime.Session is not { } session)
            {
                return ConnectionTestResult.Failed(FailureCategory.InvalidSettings, ConnectorMessage.Of(SnmpMessages.SecretMissing, ("secret", runtime.ConfigError)));
            }

            try
            {
                var response = await _client.SendAsync(session, SnmpRequest.Get([SysDescr, SysObjectId, PollPlanner.SysUpTime]), ct).ConfigureAwait(false);
                var description = response.Varbinds.FirstOrDefault(v => v.Oid == SysDescr)?.Value.Text ?? string.Empty;
                identity ??= description;
                steps[prefix] = "reachable" + (description.Length == 0 ? string.Empty : " (" + Truncate(description, 80) + ")");
                steps[prefix + ".security"] = agent.Version == SnmpVersionCode.V3
                    ? "authentication " + Security(agent)
                    : "warning: community authentication is not encrypted";
                reachable++;
                foreach (var profile in runtime.Profiles)
                {
                    foreach (var table in profile.Tables)
                    {
                        var rows = await TableWalker.WalkAsync(_client, session, [table.WalkColumns[0]], null, ct).ConfigureAwait(false);
                        steps[prefix + ".profile." + profile.Id + "." + table.Id] = rows[table.WalkColumns[0]].Count.ToString(CultureInfo.InvariantCulture) + " rows";
                    }
                }
            }
            catch (SnmpRequestException ex) when (ex.Failure == SnmpFailure.Authentication)
            {
                return ConnectionTestResult.Failed(FailureCategory.AuthenticationFailed,
                    ConnectorMessage.Of(SnmpMessages.AuthenticationFailed, ("agent", agent.Id)));
            }
            catch (SnmpRequestException ex)
            {
                steps[prefix] = "warning: unreachable (" + ex.Message + ")";
            }
        }

        if (tested.Count > 0 && reachable == 0)
        {
            return ConnectionTestResult.Failed(FailureCategory.Unreachable, ConnectorMessage.Of(SnmpMessages.AgentUnreachable, ("agent", tested[0].Agent.Id)));
        }

        var message = ConnectorMessage.Of(SnmpMessages.TestSummary, ("tested", tested.Count), ("reachable", reachable), ("agents", _agents.Count));
        var server = new ServerIdentity(identity is null ? "SNMP" : Truncate(identity, 120), typeof(SnmpConnector).Assembly.GetName().Version?.ToString(), null, steps);
        return new ConnectionTestResult(true, null, message, server);
    }

    /// <summary><c>SNMPv2-MIB::sysDescr.0</c>.</summary>
    internal const string SysDescr = "1.3.6.1.2.1.1.1.0";

    /// <summary><c>SNMPv2-MIB::sysObjectID.0</c>.</summary>
    internal const string SysObjectId = "1.3.6.1.2.1.1.2.0";

    private string Security(SnmpAgent agent)
    {
        var set = _settings.Credentials(agent.Credentials) ?? SnmpSettings.DefaultCredentials;
        return set.Auth == AuthProtocol.None ? "none (noAuthNoPriv)" : set.Auth + " / " + (set.Priv == PrivProtocol.None ? "no privacy" : set.Priv.ToString());
    }

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length] + "…";
}
