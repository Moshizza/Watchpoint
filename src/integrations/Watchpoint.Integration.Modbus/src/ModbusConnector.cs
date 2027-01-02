using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Modbus.Engine;
using Watchpoint.Integration.Modbus.Mapping;
using Watchpoint.Integration.Modbus.Protocol;
using Watchpoint.Integration.Modbus.Transport;
using Watchpoint.Integration.Sdk;
using Watchpoint.Integration.Sdk.Polling;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Modbus;

/// <summary>Modbus TCP and RTU-over-TCP connector implementation.</summary>
[Connector("modbus.server")]
public sealed class ModbusConnector : ConnectorBase, IDiscovery, IStateRefresh, ICommandExecutor
{
    /// <summary>After so many requests in a row without an answer, a whole round of polls among them, the link is made anew (C-MODBUS §4).</summary>
    internal const int SilentRequests = 10;

    private string _host = "127.0.0.1";
    private int _port = 502;
    private string _transportKind = "tcp";
    private TimeSpan _connectTimeout = TimeSpan.FromSeconds(5);
    private TimeSpan _requestTimeout = TimeSpan.FromSeconds(1);
    private int _maxInFlight = 1;

    // Reassigned wholesale (never mutated in place) so a concurrent poll's `foreach` over an already-captured
    // reference — IStateRefresh.RefreshAsync and DescribeAsync can both run while the poller is mid-cycle — keeps
    // iterating its own snapshot instead of racing ParseSettings' rebuild (INT §9: DescribeAsync may run anytime).
    private IReadOnlyList<UnitExecutionPlan> _units = [];
    private ITransport? _transport;
    private PollingLoop? _pollingLoop;
    private readonly TimeProvider? _customTimeProvider;

    /// <inheritdoc />
    protected override string RootServerNativeId => "gateway";

    /// <summary>Initializes a new instance of the <see cref="ModbusConnector"/> class.</summary>
    public ModbusConnector()
    {
    }

    /// <summary>Internal constructor for passing an injected transport and time provider in tests.</summary>
    internal ModbusConnector(ITransport transport, TimeProvider timeProvider)
    {
        _transport = transport;
        _customTimeProvider = timeProvider;
    }

    /// <summary>Gets what reads a template that is not in the settings; replaced in tests only.</summary>
    internal Func<string, string?> ReadTemplate { get; init; } = TemplateLoader.ReadBuiltIn;

    private sealed record UnitExecutionPlan(
        byte UnitId,
        string UnitNativeId,
        IReadOnlyList<DeviceTemplate> Devices,
        IReadOnlyList<PointDefinition> Points,
        IReadOnlyList<ReadBlock> Blocks,
        int MaxGap,
        int MaxRegisters,
        IReadOnlyDictionary<string, CommandDefinition> Commands)
    {
        private static readonly IReadOnlySet<DeviceKey> _none = new HashSet<DeviceKey>();

        public string? DeviceOf(PointDefinition point) => point.DeviceKey ?? (Devices.Count > 0 ? Devices[0].Key : null);

        /// <summary>What is read in a round: also nothing that the unit said it does not have.</summary>
        public IReadOnlyList<ReadBlock> BlocksWithout(IReadOnlySet<DeviceKey>? disabled, IllegalAddresses illegal) =>
            illegal.Without(BlocksWithout(disabled ?? _none), disabled is { Count: > 0 } ? 0 : MaxGap, MaxRegisters);

        /// <summary>What is read: nothing of a device that is switched off (INT §7.2), not even between the registers of two others.</summary>
        public IReadOnlyList<ReadBlock> BlocksWithout(IReadOnlySet<DeviceKey> disabled)
        {
            var on = disabled.Count == 0 ? Points : [.. Points.Where(p => DeviceOf(p) is not { } device || !disabled.Contains(new DeviceKey(UnitNativeId, device)))];
            return on.Count == Points.Count ? Blocks : ReadPlanner.PlanReads(on, maxGap: 0, MaxRegisters);
        }
    }

    /// <inheritdoc />
    public override async ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
    {
        var baseRes = await base.InitializeAsync(context, ct);
        if (!baseRes.IsSuccess)
        {
            return baseRes;
        }

        var parseRes = ParseSettings();
        if (!parseRes.IsSuccess)
        {
            return parseRes;
        }

        // No time provider: a request on the network times out on the real clock, not on the connector's.
        _transport ??= new ModbusTcpClient(
            _host,
            _port,
            rtuOverTcp: _transportKind.Equals("rtuOverTcp", StringComparison.OrdinalIgnoreCase),
            connectTimeout: _connectTimeout,
            requestTimeout: _requestTimeout,
            maxInFlight: _maxInFlight,
            logger: Logger);

        return Result.Success();
    }

    private Result ParseSettings()
    {
        if (Context.Settings.ValueKind != JsonValueKind.Object)
        {
            _units = [];
            return Result.Success();
        }

        var rawJson = Context.Settings.GetRawText();
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            _units = [];
            return Result.Success();
        }

        var node = JsonNode.Parse(rawJson)?.AsObject();
        if (node is null)
        {
            _units = [];
            return Result.Success();
        }

        if (node["host"] is JsonNode h) _host = h.GetValue<string>();
        if (node["port"] is JsonNode p)
        {
            _port = p.GetValue<int>();
            if (_port <= 0 || _port > 65535)
            {
                return Result.Failure(CommonErrors.ValidationFailed([CommonErrors.OutOfRangeAt("/port", 1, 65535)]));
            }
        }
        if (node["transport"] is JsonNode t) _transportKind = t.GetValue<string>();
        if (node["connectTimeoutMs"] is JsonNode ct) _connectTimeout = TimeSpan.FromMilliseconds(ct.GetValue<int>());
        if (node["requestTimeoutMs"] is JsonNode rt) _requestTimeout = TimeSpan.FromMilliseconds(rt.GetValue<int>());
        if (node["maxInFlight"] is JsonNode mif) _maxInFlight = mif.GetValue<int>();

        var newUnits = new List<UnitExecutionPlan>();
        var own = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (var (at, document) in (node["templates"] as JsonArray ?? []).Index())
        {
            if (document is JsonObject template && TemplateLoader.IdOf(template) is { } name && !own.TryAdd(name, template))
            {
                return Result.Failure(CommonErrors.ValidationFailed([CommonErrors.DuplicateAt($"/templates/{at.ToString(CultureInfo.InvariantCulture)}/id", name)]));
            }
        }

        var keys = new Dictionary<byte, HashSet<string>>();

        if (node["units"] is JsonArray uArr)
        {
            for (var place = 0; place < uArr.Count; place++)
            {
                if (uArr[place] is not JsonObject uObj) continue;
                var at = $"/units/{place.ToString(CultureInfo.InvariantCulture)}";
                var unitNumber = uObj["unitId"]?.GetValue<int>() ?? 1;
                if (unitNumber is < byte.MinValue or > byte.MaxValue)
                {
                    return Result.Failure(CommonErrors.ValidationFailed([CommonErrors.OutOfRangeAt($"{at}/unitId", byte.MinValue, byte.MaxValue)]));
                }

                var unitId = (byte)unitNumber;
                var templateName = uObj["template"]?.GetValue<string>() ?? "";
                var offset = uObj["offset"]?.GetValue<int>() ?? 0;
                var prefix = uObj["prefix"]?.GetValue<string>() ?? "";
                var maxGap = uObj["maxGap"]?.GetValue<int>() ?? 10;
                var maxRegs = uObj["maxRegisters"]?.GetValue<int>() ?? 120;

                Dictionary<string, string>? customNames = null;
                if (uObj["customNames"] is JsonObject cnObj)
                {
                    customNames = cnObj.ToDictionary(x => x.Key, x => x.Value!.GetValue<string>());
                }

                HashSet<string>? exclude = null;
                if (uObj["exclude"] is JsonArray exArr)
                {
                    exclude = new HashSet<string>(exArr.Select(x => x!.GetValue<string>()));
                }

                IReadOnlyList<(DeviceTemplate Device, IReadOnlyList<PointDefinition> Points)> expanded;
                try
                {
                    var text = own.TryGetValue(templateName, out var document) ? document.ToJsonString() : ReadTemplate(templateName);
                    if (text is null)
                    {
                        return Result.Failure(CommonErrors.ValidationFailed(
                            [CommonErrors.InvalidFormatAt($"{at}/template", "a template of the package or of this connection")]));
                    }

                    expanded = TemplateLoader.ExpandTemplate(TemplateLoader.ParseTemplate(text), offset, prefix, customNames, exclude);
                }
                catch (TemplateException ex)
                {
                    return Result.Failure(CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt($"{at}/template", ex.Message)]));
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException or OverflowException or NullReferenceException)
                {
                    return Result.Failure(CommonErrors.ValidationFailed(
                        [CommonErrors.InvalidFormatAt($"{at}/template", "a valid template document")]));
                }

                var unitNativeId = $"unit-{unitId}";
                var allPoints = new List<PointDefinition>();
                var devices = new List<DeviceTemplate>();
                var commands = new Dictionary<string, CommandDefinition>();

                if (!keys.TryGetValue(unitId, out var used))
                {
                    keys[unitId] = used = new HashSet<string>(StringComparer.Ordinal);
                }

                foreach (var (dev, devPoints) in expanded)
                {
                    if (!used.Add(dev.Key))
                    {
                        return Result.Failure(CommonErrors.ValidationFailed([CommonErrors.DuplicateAt($"{at}/template", dev.Key)]));
                    }

                    if (used.Count > TemplateLoader.MaxDevices)
                    {
                        return Result.Failure(CommonErrors.ValidationFailed(
                            [CommonErrors.InvalidFormatAt($"{at}/template", $"at most {TemplateLoader.MaxDevices.ToString(CultureInfo.InvariantCulture)} devices of a unit")]));
                    }

                    devices.Add(dev);
                    allPoints.AddRange(devPoints);
                    if (dev.Commands is not null)
                    {
                        foreach (var (cmdType, cmdDef) in dev.Commands)
                        {
                            commands[$"{dev.Key}:{cmdType}"] = cmdDef;
                        }
                    }
                }

                var blocks = ReadPlanner.PlanReads(allPoints, maxGap, maxRegs);
                newUnits.Add(new UnitExecutionPlan(unitId, unitNativeId, devices, allPoints, blocks, maxGap, maxRegs, commands));
            }
        }

        _units = newUnits;

        return Result.Success();
    }

    /// <inheritdoc />
    public override async ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct)
    {
        try
        {
            if (_transport is not null && !_transport.IsConnected)
            {
                await _transport.ConnectAsync(ct);
            }
            return ConnectionTestResult.Succeeded(new ServerIdentity("ModbusServer", "1.0", "MODBUS-001", new Dictionary<string, string>()));
        }
        catch (Exception ex)
        {
            return ConnectionTestResult.Failed(FailureCategory.Unreachable, ConnectorMessage.Of("connectionLost", ("reason", ex.Message)));
        }
    }

    /// <inheritdoc />
    public override ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct)
    {
        ParseSettings();
        var servers = new List<InventoryServerItem>();
        var devices = new List<InventoryDeviceItem>();

        servers.Add(new InventoryServerItem(
            NativeId: RootServerNativeId,
            ParentNativeId: null,
            TypeId: "modbus.server",
            TypeVersion: "1.0.0",
            VendorName: $"Modbus Server ({_host}:{_port})",
            VendorAttributes: new Dictionary<string, WpValue>()));

        foreach (var unit in _units)
        {
            servers.Add(new InventoryServerItem(
                NativeId: unit.UnitNativeId,
                ParentNativeId: RootServerNativeId,
                TypeId: "modbus.unit",
                TypeVersion: "1.0.0",
                VendorName: $"Modbus Unit {unit.UnitId}",
                VendorAttributes: new Dictionary<string, WpValue>()));

            foreach (var dev in unit.Devices)
            {
                devices.Add(new InventoryDeviceItem(
                    NativeId: dev.Key,
                    ServerNativeId: unit.UnitNativeId,
                    ParentNativeId: null,
                    TypeId: dev.Type,
                    TypeVersion: "1.0.0",
                    VendorName: dev.Name is not null && dev.Name.TryGetValue("en", out var enName) ? enName : dev.Key,
                    VendorAttributes: new Dictionary<string, WpValue>(),
                    UnsupportedOptionalCapabilities: [],
                    Links: []));
            }
        }

        return ValueTask.FromResult(new InventorySnapshot(servers, devices, IsComplete: true));
    }

    /// <inheritdoc />
    public ValueTask<InventorySnapshot> DiscoverAsync(IProgress<DiscoveryProgress> progress, CancellationToken ct)
    {
        progress.Report(new DiscoveryProgress(1, 1, ConnectorMessage.Of("discovering")));
        return DescribeAsync(ct);
    }

    /// <inheritdoc />
    protected override async ValueTask ConnectOnceAsync(CancellationToken ct)
    {
        var effectiveTime = _customTimeProvider ?? Context.Time;
        ModbusLog.Connecting(Logger, _host, _port, _transportKind);
        await _transport!.ConnectAsync(ct);
        ModbusLog.Connected(Logger, _host, _port);

        // Also after a stop, for which the runtime reported it as unknown.
        Context.Sink.ReportServerHealth(RootServerNativeId, Connectivity.Online);
    }

    /// <inheritdoc />
    protected override async ValueTask RunConnectedAsync(CancellationToken ct)
    {
        var effectiveTime = _customTimeProvider ?? Context.Time;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CountAnew();
        _partlySaid = false;

        _pollingLoop = new PollingLoop(
            "modbus-poller",
            TimeSpan.FromMilliseconds(500),
            async token =>
            {
                try
                {
                    await KeepLinkAsync(token);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    // No link any more: the base class says so, with the reason, and tries again.
                    ended.TrySetException(ex);
                    throw;
                }

                await EndPulsesAsync(all: false, token);
                await PollAllUnitsAsync(token);
            },
            Context.Sink,
            effectiveTime);

        try
        {
            using (ct.Register(() => ended.TrySetResult()))
            {
                await ended.Task;
            }
        }
        finally
        {
            if (_pollingLoop is not null)
            {
                _pollingLoop.Dispose();
                _pollingLoop = null;
            }
        }
    }

    /// <inheritdoc />
    public ValueTask RefreshAsync(RefreshScope scope, CancellationToken ct)
    {
        return PollAllUnitsAsync(ct);
    }

    /// <summary>The requests in a row that got no answer; a round that reads nothing or that somebody answers begins at zero again.</summary>
    private int _unanswered;

    /// <summary>Whether the last round of polls got no answer at all.</summary>
    private volatile bool _silentRound;

    /// <summary>Whether the silence was warned of; a new link does not end it, only an answer does.</summary>
    private volatile bool _silenceSaid;

    /// <summary>
    /// Connects where the link is gone, and makes it anew where nobody answers: a gateway that went away without a word leaves a link
    /// that looks open. Whether the gateway is there, only a new link says. It throws when there is none.
    /// </summary>
    private async Task KeepLinkAsync(CancellationToken ct)
    {
        if (_transport is not { } transport)
        {
            return;
        }

        if (_silentRound && Volatile.Read(ref _unanswered) is var unanswered and >= SilentRequests)
        {
            if (_silenceSaid)
            {
                ModbusLog.StillSilent(Logger, _host, _port, unanswered);
            }
            else
            {
                _silenceSaid = true;
                ModbusLog.Silent(Logger, _host, _port, unanswered);
            }

            await transport.CloseAsync(ct);
        }

        if (!transport.IsConnected)
        {
            await transport.ConnectAsync(ct);
            CountAnew();
        }
    }

    /// <summary>The gateway answered.</summary>
    private void Heard()
    {
        CountAnew();
        _silenceSaid = false;
    }

    /// <summary>An answer, or a new link.</summary>
    private void CountAnew()
    {
        Volatile.Write(ref _unanswered, 0);
        _silentRound = false;
    }

    // A refresh and the regular poll can run at the same time.
    private readonly ReadOrder _readOrder = new();

    /// <summary>What each unit refused to read. Not part of the plan: a new description of the devices does not forget it.</summary>
    private readonly ConcurrentDictionary<byte, IllegalAddresses> _illegal = new();

    /// <summary>The last value read of each point, for its report as bad.</summary>
    private readonly ConcurrentDictionary<(DeviceKey Device, string Property), WpValue> _values = new();

    private readonly PulseEnds _pulses = new();

    private async ValueTask PollAllUnitsAsync(CancellationToken cancellationToken)
    {
        var effectiveTime = _customTimeProvider ?? Context.Time;

        if (_transport is not null && !_transport.IsConnected)
        {
            await _transport.ConnectAsync(cancellationToken);
        }

        // A gateway that says nothing is no proof; where nothing is to be read, the open link has to do.
        var disabled = Context.Devices.Disabled;
        var units = _units.Select(u => (Unit: u, Blocks: u.BlocksWithout(disabled, _illegal.GetOrAdd(u.UnitId, _ => new IllegalAddresses(effectiveTime))))).ToList();
        var answered = _transport is { IsConnected: true } && units.All(u => u.Blocks.Count == 0);

        // By unit id, not by entry: a unit can have several templates.
        var troubles = new Dictionary<byte, string?>();
        foreach (var (unit, blocks) in units)
        {
            var totalPolled = 0;

            foreach (var block in blocks)
            {
                var reqPdu = CreateReadPdu(block.Table, block.StartingAddress, block.Quantity);
                ModbusPdu respPdu;
                var read = _readOrder.Begin();
                try
                {
                    respPdu = await _transport!.SendAsync(unit.UnitId, reqPdu, cancellationToken);
                }
                catch (ModbusException ex) when (IllegalAddresses.IsAboutTheRequest(ex.ExceptionCode))
                {
                    // The unit is there and lacks something of this block: the next round asks for less.
                    answered = true;
                    Heard();
                    troubles.TryAdd(unit.UnitId, null);
                    foreach (var point in _illegal[unit.UnitId].Refused(block, ex.ExceptionCode))
                    {
                        ModbusLog.PointRefused(Logger, unit.UnitId, ex.ExceptionCode, point.Table, point.Address);
                        if (unit.DeviceOf(point) is { } device)
                        {
                            var key = new DeviceKey(unit.UnitNativeId, device);
                            Context!.Sink.ReportProperty(key, point.Property, _values.GetValueOrDefault((key, point.Property)), Quality.Bad, effectiveTime.GetUtcNow());
                        }
                    }

                    continue;
                }
                catch (ModbusException ex)
                {
                    // An answer too: a gateway says so when the unit behind it does not answer.
                    troubles[unit.UnitId] = ex.Message;
                    answered = true;
                    Heard();
                    continue;
                }
                catch (Exception ex)
                {
                    troubles[unit.UnitId] = ex.Message;
                    Interlocked.Increment(ref _unanswered);
                    continue;
                }

                answered = true;
                Heard();
                troubles.TryAdd(unit.UnitId, null);
                if (respPdu.IsError)
                {
                    continue;
                }

                _illegal[unit.UnitId].Good(block);

                var data = respPdu.Data;
                if (data.Length < 1) continue;
                var payloadBytes = data.Slice(1);
                var payloadSpan = payloadBytes.Span;

                var deviceUpdates = new Dictionary<string, Dictionary<string, object?>>();

                foreach (var pt in block.Points)
                {
                    var offset = pt.Address - block.StartingAddress;
                    object decodedVal;

                    if (block.Table == ModbusTable.Coil || block.Table == ModbusTable.DiscreteInput)
                    {
                        var byteIdx = offset / 8;
                        var bitIdx = offset % 8;
                        var bitVal = byteIdx < payloadSpan.Length && (payloadSpan[byteIdx] & (1 << bitIdx)) != 0;
                        decodedVal = bitVal;
                    }
                    else
                    {
                        var byteOffset = offset * 2;
                        var requiredBytes = pt.RegisterCount * 2;
                        if (byteOffset + requiredBytes <= payloadSpan.Length)
                        {
                            var ptSpan = payloadSpan.Slice(byteOffset, requiredBytes);
                            decodedVal = DataTypes.Decode(pt.DataType, ptSpan, pt.WordOrder, pt.ByteOrder, pt.Bit, pt.Scale, pt.Offset, pt.EnumMap);
                        }
                        else
                        {
                            continue;
                        }
                    }

                    var targetDeviceKey = unit.DeviceOf(pt);
                    if (targetDeviceKey is not null)
                    {
                        if (!deviceUpdates.TryGetValue(targetDeviceKey, out var props))
                        {
                            props = new Dictionary<string, object?>();
                            deviceUpdates[targetDeviceKey] = props;
                        }
                        props[pt.Property] = decodedVal;
                    }

                    totalPolled++;
                }

                foreach (var (devId, props) in deviceUpdates)
                {
                    if (Context != null)
                    {
                        var key = new DeviceKey(unit.UnitNativeId, devId);
                        foreach (var kvp in props)
                        {
                            var wpVal = ToWpValue(kvp.Value);
                            _values[(key, kvp.Key)] = wpVal;
                            _readOrder.Report(Context.Sink, read, key, kvp.Key, wpVal, effectiveTime.GetUtcNow());
                        }
                    }
                }
            }

            ModbusLog.UnitPolled(Logger, unit.UnitId, totalPolled);
        }

        // A round that was cancelled says nothing about the units.
        if (!cancellationToken.IsCancellationRequested)
        {
            SayUnits(troubles);
        }

        if (Context != null)
        {
            await Context.Sink.FlushAsync(cancellationToken);
        }

        _silentRound = !answered;
        if (answered)
        {
            ReportAlive();
        }

        if (!_partlySaid && _illegal.Any(u => u.Value.AnyLeftOut))
        {
            _partlySaid = true;
            ReportDegraded(ConnectorMessage.Of("errors.addressesRefused",
                ("units", string.Join(", ", _illegal.Where(u => u.Value.AnyLeftOut).Select(u => u.Key).Order()))));
        }
    }

    /// <summary>Whether this connection was said to work only partly; it stays so until it is made anew.</summary>
    private volatile bool _partlySaid;

    /// <summary>The units that are said to be off: once when it begins, once when it is over.</summary>
    private readonly ConcurrentDictionary<byte, bool> _off = new();

    /// <param name="troubles">Each unit that was asked in a round, with why a request got no value, or null when all did.</param>
    private void SayUnits(Dictionary<byte, string?> troubles)
    {
        foreach (var (unit, trouble) in troubles)
        {
            if (trouble is null)
            {
                if (_off.TryRemove(unit, out _))
                {
                    ModbusLog.UnitBack(Logger, unit);
                }
            }
            else if (_off.TryAdd(unit, true))
            {
                ModbusLog.UnitOffline(Logger, unit, trouble);
            }
            else
            {
                ModbusLog.UnitStillOffline(Logger, unit, trouble);
            }
        }
    }

    private static WpValue ToWpValue(object? value)
    {
        return value switch
        {
            null => WpValue.Null,
            bool b => WpValue.Bool(b),
            short s => WpValue.Int(s),
            ushort us => WpValue.Int(us),
            int i => WpValue.Int(i),
            uint u => WpValue.Int(u),
            long l => WpValue.Int(l),
            ulong ul => WpValue.Int((long)ul),
            float f => WpValue.Decimal((decimal)f),
            double d => WpValue.Decimal((decimal)d),
            decimal dec => WpValue.Decimal(dec),
            string s => WpValue.String(s),
            _ => WpValue.String(value.ToString() ?? string.Empty)
        };
    }

    private static ModbusPdu CreateReadPdu(ModbusTable table, ushort startingAddress, ushort quantity)
    {
        var fc = table switch
        {
            ModbusTable.Coil => FunctionCodes.ReadCoils,
            ModbusTable.DiscreteInput => FunctionCodes.ReadDiscreteInputs,
            ModbusTable.Holding => FunctionCodes.ReadHoldingRegisters,
            ModbusTable.Input => FunctionCodes.ReadInputRegisters,
            _ => throw new ArgumentOutOfRangeException(nameof(table))
        };
        return ModbusPdu.BuildReadRequest(fc, startingAddress, quantity);
    }

    /// <inheritdoc />
    public async ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectorCommand command, CancellationToken ct)
    {
        var targetDevice = command.Target.Key.NativeId;
        var commandType = command.Command;

        UnitExecutionPlan? targetUnit = null;
        CommandDefinition? cmdDef = null;

        foreach (var unit in _units)
        {
            if (unit.UnitNativeId == command.Target.Key.ServerNativeId && unit.Commands.TryGetValue($"{targetDevice}:{commandType}", out var cd))
            {
                targetUnit = unit;
                cmdDef = cd;
                break;
            }
        }

        if (targetUnit is null || cmdDef is null)
        {
            return ConnectorCommandResult.NotSupported();
        }

        var effectiveTime = _customTimeProvider ?? Context.Time;
        var length = TimeSpan.Zero;
        if (cmdDef.Pulse is { } pulse && !CommandMapper.TryPulseLength(pulse, command.Arguments, out length))
        {
            return ConnectorCommandResult.Failed(FailureCategory.NotSupported, ConnectorMessage.Of("errors.pulseLength"));
        }

        try
        {
            if (_transport is not null && !_transport.IsConnected)
            {
                await _transport.ConnectAsync(ct);
            }

            var end = cmdDef.Pulse is null ? null : new PulseEnd(command.Target.Key, targetUnit.UnitId, cmdDef, command, effectiveTime.GetUtcNow() + length);
            await _pulses.BeginAsync(command.Target.Key, end, written => CommandMapper.ExecuteCommandAsync(
                _transport!,
                targetUnit.UnitId,
                cmdDef,
                command,
                readBack: async (tbl, addr, qty) =>
                {
                    var pdu = CreateReadPdu(tbl, addr, qty);
                    var resp = await _transport!.SendAsync(targetUnit.UnitId, pdu, ct);
                    return resp.Data.Length > 1 ? resp.Data.Slice(1) : resp.Data;
                },
                firstWritten: written,
                cancellationToken: ct), ct);
            Heard();
            if (end is not null)
            {
                // Whatever ends this wait early, the output goes back: EndPulsesAsync does what is not done here.
                await Task.Delay(length, effectiveTime, ct);
                await EndPulseAsync(end, ct);
                Heard();
            }

            if (Logger.IsEnabled(LogLevel.Information))
            {
                var cmdIdStr = command.CommandId.ToString();
                ModbusLog.CommandExecuted(Logger, cmdIdStr, commandType, targetUnit.UnitId);
            }
            return ConnectorCommandResult.Succeeded();
        }
        catch (ModbusException ex)
        {
            Heard();
            return ConnectorCommandResult.Failed(FailureCategory.RefusedBySystem, ConnectorMessage.Of("errors.refused", ("reason", ex.Message)));
        }
        catch (IOException ex)
        {
            return ConnectorCommandResult.Failed(FailureCategory.ConnectionDown, ConnectorMessage.Of("errors.connectionLost", ("reason", ex.Message)));
        }
        catch (TimeoutException ex)
        {
            return ConnectorCommandResult.Failed(FailureCategory.Timeout, ConnectorMessage.Of("errors.timeout", ("reason", ex.Message)));
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested || effectiveTime.GetUtcNow() >= command.Deadline)
        {
            return ConnectorCommandResult.Failed(FailureCategory.Timeout, ConnectorMessage.Of("errors.timeout", ("reason", ex.Message)));
        }
        catch (Exception ex)
        {
            if (Logger.IsEnabled(LogLevel.Error))
            {
                var cmdIdStr = command.CommandId.ToString();
                ModbusLog.CommandFailed(Logger, cmdIdStr, commandType, targetUnit.UnitId, ex.Message, ex);
            }
            return ConnectorCommandResult.Failed(FailureCategory.InternalError, ConnectorMessage.Of("errors.commandFailed", ("reason", ex.Message)));
        }
    }

    private async Task EndPulseAsync(PulseEnd end, CancellationToken ct)
    {
        if (await _pulses.EndAsync(end, () => CommandMapper.EndPulseAsync(_transport!, end.UnitId, end.Command, end.Request, ct), ct) && end.WasLate)
        {
            ModbusLog.PulseEnded(Logger, end.Device.NativeId);
        }
    }

    /// <summary>Puts the outputs back whose command could not: the link was lost in between, or the command was given up.</summary>
    /// <param name="all">Also those that are not due yet: the connection stops, and nobody would do it later.</param>
    /// <param name="ct">Cancellation.</param>
    private async Task EndPulsesAsync(bool all, CancellationToken ct)
    {
        var now = (_customTimeProvider ?? Context.Time).GetUtcNow();
        foreach (var end in _pulses.Open.Where(e => all || e.Due <= now))
        {
            try
            {
                await EndPulseAsync(end, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Tried again in the next round, as long as the connection runs.
                if (end.SayLate())
                {
                    ModbusLog.PulsePending(Logger, end.Device.NativeId, ex.Message);
                }
            }
        }
    }

    /// <inheritdoc />
    protected override async ValueTask DisconnectAsync(CancellationToken ct)
    {
        if (_transport is not null)
        {
            if (_transport.IsConnected)
            {
                try
                {
                    await EndPulsesAsync(all: true, ct);
                }
                catch (OperationCanceledException)
                {
                    // No time left.
                }
            }

            foreach (var end in _pulses.Open)
            {
                ModbusLog.PulseLeftOpen(Logger, end.Device.NativeId);
            }

            await _transport.DisposeAsync();
        }
    }
}
