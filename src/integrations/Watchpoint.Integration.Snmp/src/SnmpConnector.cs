using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using OctetString = Lextm.SharpSnmpLib.OctetString;
using UserRegistry = Lextm.SharpSnmpLib.Security.UserRegistry;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Sdk;
using Watchpoint.Integration.Sdk.Polling;
using Watchpoint.Integration.Sdk.Resilience;
using Watchpoint.Integration.Sdk.Settings;
using Watchpoint.Integration.Snmp.Commands;
using Watchpoint.Integration.Snmp.Mib;
using Watchpoint.Integration.Snmp.Polling;
using Watchpoint.Integration.Snmp.Profiles;
using Watchpoint.Integration.Snmp.Traps;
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
public sealed partial class SnmpConnector : ConnectorBase, IStateRefresh, ICommandExecutor, IDiagnostics
{
    internal const string InventoryHashKey = "inventory.hash";
    /// <summary>Longest deadline given a timer; later deadlines are left to the caller's token.</summary>
    private static readonly TimeSpan _maxDeadlineTimer = TimeSpan.FromDays(1);

    internal const string TypeVersion = "1.0.0";
    internal const string ProfileUnknownCode = "snmp.settings.profile_unknown";
    internal const string UnreachableReason = "agentUnreachable";
    internal const string ConfigErrorFault = "configError";
    internal const int TestAgentLimit = 5;

    /// <summary>The share key of the trap port: every SNMP connection of the node shares one socket (C-SNMP §6.3).</summary>
    internal const string TrapShareKey = "snmp-traps";

    /// <summary>The server that receives traps from unknown sources when <c>traps.acceptUnknownSources</c> is set.</summary>
    internal const string UnknownSourcesServer = "unknownSources";

    internal const string EngineBootsKey = "engine.boots";

    /// <summary>How long an inform's request id is remembered to recognise retransmissions.</summary>
    internal static readonly TimeSpan DuplicateWindow = TimeSpan.FromSeconds(30);

    /// <summary>How often a trap from the same unknown source is logged.</summary>
    internal static readonly TimeSpan UnknownSourceLogInterval = TimeSpan.FromMinutes(10);

    /// <summary>How long inventory changes are gathered before one report (as C-MQTT §6.1).</summary>
    internal static readonly TimeSpan InventoryDebounce = TimeSpan.FromSeconds(2);

    private readonly Func<IConnectorContext, ISnmpClient> _clientFactory;
    private readonly List<IDisposable> _jobs = [];
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();
    private readonly Lock _stateLock = new();

    // A poll can have read a value before a command changed it, and report it after the read-back.
    private readonly ReadOrder _readOrder = new();
    private SnmpSettings _settings = SnmpSettings.Empty;
    private MibRepository _mibs = null!;
    private IReadOnlyList<MibImportResult> _imports = [];
    private Dictionary<string, DeviceProfile> _profiles = new(StringComparer.Ordinal);
    private Dictionary<string, AgentRuntime> _agents = new(StringComparer.Ordinal);
    private ISnmpClient _client = null!;
    private SnmpTrace _trace = null!;
    private CancellationTokenSource? _runCts;

    /// <summary>Cancelled when the connector stops; set before anything can poll, and still cancelled afterwards.</summary>
    private CancellationToken _run;
    /// <summary>The informs of <see cref="Informs"/> whose events the sink still holds (C-SNMP §6.3): not acknowledged yet.</summary>
    private readonly ConcurrentDictionary<string, bool> _heldInforms = new(StringComparer.Ordinal);
    private readonly UnfinishedReports _unfinished = new();
    private readonly UnknownSourceLog _unknownLog = new(UnknownSourceLogInterval);
    private int _inventoryPending;
    private DateTimeOffset _informsFullLogged = DateTimeOffset.MinValue;
    private long _skipped;
    private TrapReceiver _receiver = null!;
    private InboundRegistration? _trapRegistration;
    private string? _trapError;

    /// <summary>Creates a connector that talks to agents over UDP.</summary>
    public SnmpConnector()
        : this(CreateClient)
    {
    }

    internal SnmpConnector(Func<IConnectorContext, ISnmpClient> clientFactory)
    {
        _clientFactory = clientFactory;
        Informs = new InformMemory(DuplicateWindow, _heldInforms.ContainsKey);
    }

    internal InformMemory Informs { get; }

    private static UdpSnmpClient CreateClient(IConnectorContext context)
    {
        var logger = context.Logging.CreateLogger<SnmpConnector>();
        return new UdpSnmpClient(context.Time, dropped: (source, count) => SnmpLog.DatagramsDropped(logger, count, source));
    }

    internal SnmpSettings Settings => _settings;

    internal MibRepository Mibs => _mibs;

    internal IReadOnlyList<MibImportResult> Imports => _imports;

    internal IReadOnlyDictionary<string, DeviceProfile> Profiles => _profiles;

    internal IReadOnlyDictionary<string, AgentRuntime> Agents => _agents;

    internal ISnmpClient Client => _client;

    internal long SkippedPolls => Interlocked.Read(ref _skipped);

    internal TrapStats TrapCounters { get; } = new();

    internal TrapReceiver Receiver => _receiver;

    /// <summary>Gets why the trap port could not be registered, if it could not.</summary>
    internal string? TrapError => _trapError;

    internal bool TrapsListening => _trapRegistration is not null;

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

        // From here on a refresh may poll, before StartAsync has connected: what it starts must end with this connector.
        _runCts = CancellationTokenSource.CreateLinkedTokenSource(context.Stopping);
        _run = _runCts.Token;
        _client = _clientFactory(context);
        _trace = new SnmpTrace(Logger);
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

        var users = new UserRegistry();
        foreach (var session in _agents.Values.Select(r => r.Session).OfType<AgentSession>())
        {
            if (session.User is { } user && session.Privacy is { } privacy && users.Find(user) is null)
            {
                users.Add(user, privacy);
            }
        }

        // RFC 3414: engine boots grow at every start, so senders resynchronise their time window with this receiver.
        var previousBoots = await context.Store.GetAsync(EngineBootsKey, ct).ConfigureAwait(false);
        var boots = previousBoots is { Length: 4 } ? Math.Min(BitConverter.ToInt32(previousBoots) + 1, int.MaxValue - 1) : 1;
        await context.Store.SetAsync(EngineBootsKey, BitConverter.GetBytes(boots), ct).ConfigureAwait(false);
        _receiver = new TrapReceiver(users, TrapReceiver.EngineIdOf(context.Connection.Id), boots, context.Time);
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

        runtime.Session.Trace = _trace;
        runtime.Poller = new AgentPoller(_client, runtime.Session, runtime.Profiles, Context.Time);
    }

    private async ValueTask<string?> SecretAsync(string fieldId, CancellationToken ct)
    {
        using var secret = await Context.Secrets.GetAsync(fieldId, ct).ConfigureAwait(false);
        var text = secret?.UseAsString(value => value);
        _trace.AddSecret(text ?? string.Empty);
        return text;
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

        if (_settings.Traps is { Enabled: true, AcceptUnknownSources: true })
        {
            servers.Add(new InventoryServerItem(UnknownSourcesServer, null, ProfileLoader.AgentType, TypeVersion, "Unknown trap sources",
                new Dictionary<string, WpValue>()));
            devices.Add(new InventoryDeviceItem(ProfileLoader.AgentDeviceId, UnknownSourcesServer, null, ProfileLoader.AgentDeviceType, TypeVersion,
                "Unknown trap sources", new Dictionary<string, WpValue>(), [], []));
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
    /// <remarks>The wait follows the connector's run (not the caller's token, which may be <c>None</c> for a refresh), so stopping flushes it.</remarks>
    private void InventoryChanged()
    {
        if (Interlocked.Exchange(ref _inventoryPending, 1) == 0)
        {
            Track(FlushInventoryAsync(_run));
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

    /// <summary>None: each agent is a server of its own, and its polls say how it is.</summary>
    protected override string RootServerNativeId => string.Empty;

    /// <inheritdoc />
    protected override async ValueTask ConnectOnceAsync(CancellationToken ct)
    {
        await ReportInventoryIfChangedAsync(ct).ConfigureAwait(false);
        if (_jobs.Count > 0)
        {
            return;
        }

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
        await StartTrapsAsync(ct).ConfigureAwait(false);
        foreach (var group in _agents.Values.Where(r => r.Poller is not null).GroupBy(r => r.Agent.Interval).OrderBy(g => g.Key))
        {
            var members = group.ToArray();
            var interval = group.Key;
            _jobs.Add(Context.Scheduler.SchedulePolling(JobName(interval), interval, _ => StartRoundAsync(members, interval),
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
        await _unfinished.FinishAsync().ConfigureAwait(false);
        if (_trapRegistration is { } registration)
        {
            _trapRegistration = null;
            await registration.DisposeAsync().ConfigureAwait(false);
        }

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

    private ValueTask StartRoundAsync(AgentRuntime[] members, TimeSpan interval)
    {
        for (var i = 0; i < members.Length; i++)
        {
            Track(RunScheduledAsync(members[i], Offset(i, members.Length, interval), _run));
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

    /// <summary>
    /// Whether the agent has devices that are switched off, and none that is on (INT §7.2): it is not contacted. One request reads all
    /// devices of an agent, so that it is asked as long as one of them is on.
    /// </summary>
    private bool SwitchedOff(string agent) =>
        Context.Devices.Disabled.Any(k => k.ServerNativeId == agent) && !Context.Devices.All.Any(d => d.Key.ServerNativeId == agent);

    /// <summary>
    /// Polls an agent and reports what it means. While a poll is running, a scheduled one is skipped; a refresh waits for it and then
    /// polls once more, since the running poll may have read a value before it changed. Refreshes that wait together share that poll.
    /// </summary>
    internal async ValueTask PollNowAsync(AgentRuntime runtime, CommandPriority priority, CancellationToken ct)
    {
        if (runtime.Poller is not { } poller)
        {
            return;
        }

        if (SwitchedOff(runtime.Agent.Id))
        {
            // Nothing is known of it meanwhile: when a device is switched on again, the first poll reports anew.
            SetState(runtime, AgentState.Unknown, null);
            ReportAlive(runtime.Agent.Interval);
            return;
        }

        var asked = runtime.LastStarted;
        while (true)
        {
            var turn = runtime.Enter(asked, out var running);
            if (turn == PollTurn.Started)
            {
                break;
            }

            if (turn == PollTurn.Done)
            {
                return;
            }

            if (priority == CommandPriority.Background)
            {
                var skipped = Interlocked.Increment(ref _skipped);
                if (runtime.Skipped())
                {
                    SnmpLog.PollSkipped(Logger, runtime.Agent.Id);
                }
                else
                {
                    SnmpLog.PollSkippedAgain(Logger, runtime.Agent.Id);
                }

                Context.Metrics.SetGauge("polls_skipped", skipped);
                return;
            }

            await running.WaitAsync(ct).ConfigureAwait(false);
        }

        if (priority == CommandPriority.Background && runtime.OnTime())
        {
            SnmpLog.OnTimeAgain(Logger, runtime.Agent.Id);
        }

        var completed = false;
        try
        {
            var started = Context.Time.GetTimestamp();
            PollResult? result = null;
            var read = 0L;
            SnmpRequestException? failure = null;
            try
            {
                result = await Context.Gate.RunAsync(priority, c =>
                {
                    read = _readOrder.Begin();
                    return poller.PollAsync(c);
                }, ct).ConfigureAwait(false);
            }
            catch (SnmpRequestException ex)
            {
                failure = ex;
            }

            var elapsed = Context.Time.GetElapsedTime(started);
            Context.Metrics.CountRequest("poll", result is not null, elapsed);
            if (result is not null)
            {
                Process(runtime, result, read, elapsed, ct);
            }
            else
            {
                Fail(runtime, failure!);
            }

            completed = true;

            // An agent that stays unreachable is said once; the connector works all the same, and the next poll can be an hour away.
            ReportAlive(runtime.Agent.Interval);
        }
        finally
        {
            runtime.Exit(completed);
        }
    }

    // ------------------------------------------------------------------ reports

    private void Process(AgentRuntime runtime, PollResult result, long read, TimeSpan elapsed, CancellationToken ct)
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
            _readOrder.Report(Context.Sink, read, new DeviceKey(agent.Id, update.Device ?? ProfileLoader.AgentDeviceId), update.Path, update.Value);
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
            InventoryChanged();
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
                case AgentState.Unknown:
                    Context.Sink.ReportServerHealth(agent.Id, Connectivity.Unknown, null, "devicesDisabled");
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

    // ------------------------------------------------------------------ traps

    private IPAddress TrapBindAddress => _settings.Traps.BindAddress is { } text && IPAddress.TryParse(text, out var address) ? address : IPAddress.Any;

    private async ValueTask StartTrapsAsync(CancellationToken ct)
    {
        if (!_settings.Traps.Enabled || _trapRegistration is not null)
        {
            return;
        }

        try
        {
            _trapRegistration = await Context.Inbound.RegisterUdpAsync(_settings.Traps.Port, TrapBindAddress, TrapShareKey, OnTrapAsync, ct)
                .ConfigureAwait(false);
            _trapError = null;
        }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException or UnauthorizedAccessException or NotSupportedException)
        {
            _trapError = ex.Message;
            SnmpLog.PortUnavailable(Logger, _settings.Traps.Port, ex.Message);
        }
    }

    /// <summary>Finds the agent a trap source belongs to: its <c>trapSources</c>, else (none configured) its resolved address.</summary>
    internal AgentRuntime? AgentOf(IPAddress source)
    {
        var address = source.IsIPv4MappedToIPv6 ? source.MapToIPv4() : source;
        foreach (var runtime in _agents.Values)
        {
            var sources = runtime.Agent.TrapSources;
            if (sources.Count > 0 ? sources.Any(n => n.Contains(address)) : address.Equals(runtime.Session?.Endpoint?.Address))
            {
                return runtime;
            }
        }

        return null;
    }

    /// <summary>Handles one datagram of the shared trap port (C-SNMP §6.3).</summary>
    internal async ValueTask OnTrapAsync(UdpDatagram datagram, CancellationToken ct)
    {
        var source = datagram.Remote.Address.IsIPv4MappedToIPv6 ? datagram.Remote.Address.MapToIPv4() : datagram.Remote.Address;
        var runtime = AgentOf(source);
        if (runtime is null && !_settings.Traps.AcceptUnknownSources)
        {
            // Another connection on the shared port may own this source: count it, log it now and then.
            if (_trace.Enabled)
            {
                _trace.Write("RECEIVED", datagram.Remote + " datagram from an unknown source, ignored", datagram.Data.Length);
            }

            TrapStats.Count(ref TrapCounters.UnknownSources);
            var now = Context.Time.GetUtcNow();
            var key = source.ToString();
            TrapCounters.Record(new TrapRecord(now, key, string.Empty, string.Empty, "unknown source"));
            switch (_unknownLog.Next(key, now))
            {
                case UnknownSourceLine.Source:
                    SnmpLog.TrapUnknownSource(Logger, key);
                    break;
                case UnknownSourceLine.Full:
                    SnmpLog.TrapUnknownSourcesFull(Logger, UnknownSourceLog.MaxPerInterval);
                    break;
                default:
                    break;
            }

            return;
        }

        var decoded = _receiver.Decode(datagram.Data);
        if (_trace.Enabled)
        {
            var what = decoded.Notification is { } n
                ? $"{datagram.Remote} {(n.IsInform ? "inform" : "trap")} {n.Oid}"
                : $"{datagram.Remote} {(decoded.Reply is null ? "datagram not decoded" : "engine request")}";
            _trace.Write("RECEIVED", what, datagram.Data.Length, decoded.Notification?.Varbinds);
        }

        if (decoded.Reply is { } immediate && datagram.Reply is { } send)
        {
            if (_trace.Enabled)
            {
                _trace.Write("SENT", datagram.Remote + " report", immediate.Length);
            }

            await send(immediate, ct).ConfigureAwait(false);
        }

        if (decoded.Notification is not { } notification)
        {
            if (decoded.Problem is not null)
            {
                TrapStats.Count(ref TrapCounters.Undecodable);
                TrapCounters.Record(new TrapRecord(Context.Time.GetUtcNow(), source.ToString(), string.Empty, string.Empty, decoded.Problem));
            }

            return;
        }

        TrapStats.Count(ref TrapCounters.Received);
        if (runtime is not null && notification.Community is { } community && runtime.Session?.Community?.ToString() != community)
        {
            TrapStats.Count(ref TrapCounters.BadCommunity);
            TrapCounters.Record(new TrapRecord(Context.Time.GetUtcNow(), source.ToString(), SnmpSettingsParser.VersionText(notification.Version),
                _mibs.NameOf(notification.Oid), "wrong community"));
            return;
        }

        var informKey = notification.IsInform ? datagram.Remote + "/" + notification.DuplicateKey : string.Empty;
        if (notification.IsInform && IsDuplicate(informKey))
        {
            TrapStats.Count(ref TrapCounters.Duplicates);
            if (!_heldInforms.ContainsKey(informKey))
            {
                await AcknowledgeAsync(datagram, notification, ct).ConfigureAwait(false);
            }

            return;
        }

        var server = runtime?.Agent.Id ?? UnknownSourcesServer;
        IReadOnlyList<TrapEvent> events;
        lock (_stateLock)
        {
            events = runtime is null
                ? TrapMapper.Map(notification, [], _mibs, _ => false, source.ToString())
                : TrapMapper.Map(notification, runtime.Profiles, _mibs, runtime.Devices.ContainsKey);
        }

        var at = Context.Time.GetUtcNow();
        var debug = Logger.IsEnabled(LogLevel.Debug);
        var sourceText = source.ToString();
        foreach (var e in events)
        {
            Context.Sink.ReportEvent(new DeviceKey(server, e.Device), e.Event, e.Payload, at);
            if (debug)
            {
                var device = server + "/" + e.Device;
                SnmpLog.TrapMapped(Logger, notification.Oid, sourceText, device);
            }
        }

        TrapStats.Count(ref events.Any(e => e.Event != TrapMapper.TrapReceived) ? ref TrapCounters.Mapped : ref TrapCounters.Unmapped);
        TrapCounters.Record(new TrapRecord(at, sourceText, SnmpSettingsParser.VersionText(notification.Version), _mibs.NameOf(notification.Oid),
            string.Join(", ", events.Select(e => server + "/" + e.Device + " " + e.Event))));
        if (notification.IsInform)
        {
            var accepting = AcceptInformAsync(datagram, notification, informKey, [.. events.Select(e => new DeviceKey(server, e.Device)).Distinct()], ct);
            _unfinished.Add(accepting);
            await accepting.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Acknowledges an inform once its events are durable (or rejected): an unacknowledged one is sent again. Also when the connector stops
    /// meanwhile, or the next instance reports the events a second time.
    /// </summary>
    private async Task AcceptInformAsync(UdpDatagram datagram, TrapNotification inform, string key, IReadOnlyCollection<DeviceKey> devices, CancellationToken ct)
    {
        using var grace = new StopGrace(ct);
        await Context.Sink.FlushAsync(grace.Token).ConfigureAwait(false);
        var settled = Context.Sink.FlushAsync(devices, CancellationToken.None).AsTask();
        if (settled.IsCompleted)
        {
            await settled.ConfigureAwait(false);
            await AcknowledgeAsync(datagram, inform, grace.Token).ConfigureAwait(false);
        }
        else
        {
            // Held for a device that is not imported yet: wait apart, the traps behind it go on. The sink bounds how many wait.
            _heldInforms[key] = true;
            _unfinished.Add(AcknowledgeWhenSettledAsync(datagram, inform, key, settled));
        }
    }

    /// <summary>Gets the informs whose acknowledgement waits for the sink (tests).</summary>
    internal int HeldInforms => _heldInforms.Count;

    private async Task AcknowledgeWhenSettledAsync(UdpDatagram datagram, TrapNotification inform, string key, Task settled)
    {
        try
        {
            await settled.ConfigureAwait(false);

            // Retransmissions under way are recognised from now on for the whole window, and acknowledged.
            Informs.Refresh(key, Context.Time.GetUtcNow());
            _heldInforms.TryRemove(key, out _);
            await AcknowledgeAsync(datagram, inform, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The connection stopped and the event is lost: unacknowledged, the agent sends the inform again.
            Informs.Remove(key);
            _heldInforms.TryRemove(key, out _);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // The port is closed: a retransmission is acknowledged as a duplicate, or the connection is gone.
        }
    }

    private bool IsDuplicate(string key)
    {
        var now = Context.Time.GetUtcNow();
        var seen = Informs.Seen(key, now, out var full);
        if (full && now - _informsFullLogged >= TimeSpan.FromMinutes(1))
        {
            _informsFullLogged = now;
            SnmpLog.InformsForgotten(Logger, Informs.Max);
        }

        return seen;
    }

    private async ValueTask AcknowledgeAsync(UdpDatagram datagram, TrapNotification inform, CancellationToken ct)
    {
        if (datagram.Reply is { } send)
        {
            var response = _receiver.Acknowledge(inform);
            if (_trace.Enabled)
            {
                _trace.Write("SENT", datagram.Remote + " inform response", response.Length);
            }

            await send(response, ct).ConfigureAwait(false);
            TrapStats.Count(ref TrapCounters.Acknowledged);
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
            return ConnectorCommandResult.NotSupported();   // not one of this connection's agents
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

        // The command deadline (INT §7) bounds the SET and its read-back, on the connector's clock.
        var remaining = command.Deadline - Context.Time.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            return ConnectorCommandResult.Failed(FailureCategory.Timeout, ConnectorMessage.Of(SnmpMessages.CommandTimeout, ("agent", runtime.Agent.Id)));
        }

        using var deadline = remaining < _maxDeadlineTimer ? new CancellationTokenSource(remaining, Context.Time) : new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            var response = await Context.Gate.RunAsync(command.Priority, c => _client.SendAsync(session, SnmpRequest.Set(varbinds), c), linked.Token)
                .ConfigureAwait(false);
            var result = SetMapper.Map(response);
            if (result.Outcome == CommandOutcome.Succeeded)
            {
                await ReadBackAsync(runtime, session, found.Table, found.Index, key, varbinds, command, linked.Token).ConfigureAwait(false);
            }

            return result;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return ConnectorCommandResult.Failed(FailureCategory.Timeout, ConnectorMessage.Of(SnmpMessages.CommandTimeout, ("agent", runtime.Agent.Id)));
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
        var read = 0L;
        try
        {
            response = await Context.Gate.RunAsync(command.Priority, c =>
                {
                    read = _readOrder.Begin();
                    return _client.SendAsync(session, SnmpRequest.Get(varbinds.Select(v => v.Oid)), c);
                }, ct)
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
                    _readOrder.Report(Context.Sink, read, key, column.Property!, value, causedByCommand: command.CommandId);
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

        if (_settings.Traps.Enabled)
        {
            steps["traps"] = await TestTrapPortAsync(ct).ConfigureAwait(false);
        }

        if (tested.Count > 0 && reachable == 0)
        {
            return ConnectionTestResult.Failed(FailureCategory.Unreachable, ConnectorMessage.Of(SnmpMessages.AgentUnreachable, ("agent", tested[0].Agent.Id)));
        }

        var message = ConnectorMessage.Of(SnmpMessages.TestSummary, ("tested", tested.Count), ("reachable", reachable), ("agents", _agents.Count));
        var server = new ServerIdentity(identity is null ? "SNMP" : Truncate(identity, 120), typeof(SnmpConnector).Assembly.GetName().Version?.ToString(), null, steps);
        return new ConnectionTestResult(true, null, message, server);
    }

    /// <summary>Checks the trap port: listening already, or free to bind (shared with other SNMP connections), or in use.</summary>
    private async ValueTask<string> TestTrapPortAsync(CancellationToken ct)
    {
        var port = _settings.Traps.Port.ToString(CultureInfo.InvariantCulture);
        if (_trapRegistration is not null)
        {
            return "UDP " + port + " listening";
        }

        try
        {
            var probe = await Context.Inbound.RegisterUdpAsync(_settings.Traps.Port, TrapBindAddress, TrapShareKey, (_, _) => ValueTask.CompletedTask, ct)
                .ConfigureAwait(false);
            await probe.DisposeAsync().ConfigureAwait(false);
            return "UDP " + port + " available";
        }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException or UnauthorizedAccessException or NotSupportedException)
        {
            return "warning: UDP " + port + " in use by another program (" + ex.Message + ")";
        }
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
