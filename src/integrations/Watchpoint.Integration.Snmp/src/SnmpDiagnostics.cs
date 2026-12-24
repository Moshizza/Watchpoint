using System.Globalization;
using System.Text;
using System.Text.Json;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Snmp.Mib;
using Watchpoint.Integration.Snmp.Polling;
using Watchpoint.Integration.Snmp.Transport;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Snmp;

/// <summary>Diagnostics of the SNMP connector (spec C-SNMP §8): get, walk, set, importMib, lookup, traps, stats.</summary>
public sealed partial class SnmpConnector
{
    /// <summary>The <c>get</c> action.</summary>
    public const string GetAction = "get";

    /// <summary>The <c>walk</c> action.</summary>
    public const string WalkAction = "walk";

    /// <summary>The <c>set</c> action (audited: log 5440).</summary>
    public const string SetAction = "set";

    /// <summary>The <c>importMib</c> action.</summary>
    public const string ImportMibAction = "importMib";

    /// <summary>The <c>lookup</c> action.</summary>
    public const string LookupAction = "lookup";

    /// <summary>The <c>traps</c> action.</summary>
    public const string TrapsAction = "traps";

    /// <summary>The <c>stats</c> action.</summary>
    public const string StatsAction = "stats";

    internal const string UnknownAgentCode = "snmp.diagnostics.unknown_agent";
    internal const string UnknownActionCode = "snmp.diagnostics.unknown_action";
    internal const string OidUnresolvedCode = "snmp.diagnostics.oid_unresolved";
    internal const string InvalidValueCode = "snmp.diagnostics.invalid_value";
    internal const int MaxGetOids = 50;
    internal const int DefaultWalk = 1000;
    internal const int MaxTraps = TrapStatsCapacity;

    private const int TrapStatsCapacity = Traps.TrapStats.RecentCapacity;

    private static readonly string[] _setTypes = ["Integer32", "OctetString", "IpAddress", "Unsigned32", "Gauge32", "TimeTicks", "ObjectIdentifier"];

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<DiagnosticItem>> GetDiagnosticsAsync(CancellationToken ct)
    {
        int online, unreachable, configError;
        lock (_stateLock)
        {
            online = _agents.Values.Count(a => a.State == AgentState.Online);
            unreachable = _agents.Values.Count(a => a.State == AgentState.Unreachable);
            configError = _agents.Values.Count(a => a.State is AgentState.AuthenticationFailed or AgentState.ConfigError);
        }

        var traps = TrapCounters;
        IReadOnlyList<DiagnosticItem> items =
        [
            new("agentsOnline", ConnectorMessage.Of(SnmpMessages.DiagnosticOnline), WpValue.Int(online)),
            new("agentsUnreachable", ConnectorMessage.Of(SnmpMessages.DiagnosticUnreachable), WpValue.Int(unreachable),
                unreachable > 0 ? DiagnosticLevel.Error : DiagnosticLevel.Info),
            new("agentsConfigError", ConnectorMessage.Of(SnmpMessages.DiagnosticConfigError), WpValue.Int(configError),
                configError > 0 ? DiagnosticLevel.Error : DiagnosticLevel.Info),
            new("pollsSkipped", ConnectorMessage.Of(SnmpMessages.DiagnosticSkipped), WpValue.Int(SkippedPolls),
                SkippedPolls > 0 ? DiagnosticLevel.Warning : DiagnosticLevel.Info),
            new("trapPort", ConnectorMessage.Of(SnmpMessages.DiagnosticTrapPort),
                WpValue.String(!_settings.Traps.Enabled ? "off" : TrapsListening ? "listening" : "unavailable"),
                _settings.Traps.Enabled && !TrapsListening ? DiagnosticLevel.Warning : DiagnosticLevel.Info),
            new("trapsReceived", ConnectorMessage.Of(SnmpMessages.DiagnosticTraps), WpValue.Int(Interlocked.Read(ref traps.Received))),
            new("trapsUnknownSource", ConnectorMessage.Of(SnmpMessages.DiagnosticUnknownSources), WpValue.Int(Interlocked.Read(ref traps.UnknownSources)),
                Interlocked.Read(ref traps.UnknownSources) > 0 ? DiagnosticLevel.Warning : DiagnosticLevel.Info),
            new("informsForgotten", ConnectorMessage.Of(SnmpMessages.DiagnosticInformsForgotten), WpValue.Int(Informs.Forgotten),
                Informs.Forgotten > 0 ? DiagnosticLevel.Warning : DiagnosticLevel.Info),
        ];
        return ValueTask.FromResult(items);
    }

    /// <inheritdoc />
    public async ValueTask<Result<ConnectorMessage>> RunActionAsync(string actionId, JsonElement args, CancellationToken ct)
    {
        switch (actionId)
        {
            case GetAction:
                return await GetAsync(args, ct).ConfigureAwait(false);
            case WalkAction:
                return await WalkAsync(args, ct).ConfigureAwait(false);
            case SetAction:
                return await SetAsync(args, ct).ConfigureAwait(false);
            case ImportMibAction:
                return ImportMib(args);
            case LookupAction:
                return Lookup(args);
            case TrapsAction:
                {
                    var last = Math.Clamp(IntArg(args, "last") ?? 50, 1, MaxTraps);
                    var text = new StringBuilder();
                    foreach (var trap in TrapCounters.Recent(last))
                    {
                        text.Append(trap.At.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)).Append(' ').Append(trap.Source)
                            .Append(' ').Append(trap.Version).Append(' ').Append(trap.Notification).Append(" → ").Append(trap.Outcome).Append('\n');
                    }

                    return ConnectorMessage.Of(SnmpMessages.TrapsResult, ("count", TrapCounters.Recent(last).Count), ("traps", text.ToString().TrimEnd()));
                }

            case StatsAction:
                return Stats();
            default:
                return CommonErrors.ValidationFailed([FieldError.Create("/actionId", ErrorCode.FromTrusted(UnknownActionCode), ("actionId", actionId))]);
        }
    }

    private async ValueTask<Result<ConnectorMessage>> GetAsync(JsonElement args, CancellationToken ct)
    {
        if (AgentArg(args) is not { } agent)
        {
            return UnknownAgent(args);
        }

        var symbols = args.TryGetProperty("oids", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(o => o.ValueKind == JsonValueKind.String).Select(o => o.GetString()!).Take(MaxGetOids).ToList()
            : [];
        if (symbols.Count == 0)
        {
            return CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/oids")]);
        }

        var oids = new List<string>();
        for (var i = 0; i < symbols.Count; i++)
        {
            if (!_mibs.TryResolve(symbols[i], out var oid))
            {
                return Unresolved("/oids/" + i.ToString(CultureInfo.InvariantCulture), symbols[i]);
            }

            oids.Add(oid);
        }

        return await RequestAsync(agent, SnmpRequest.Get(oids), response => ConnectorMessage.Of(SnmpMessages.GetResult, ("agentId", agent.Agent.Id),
            ("status", SnmpErrorStatus.Name(response.ErrorStatus)), ("values", Describe(response.Varbinds))), ct).ConfigureAwait(false);
    }

    private async ValueTask<Result<ConnectorMessage>> WalkAsync(JsonElement args, CancellationToken ct)
    {
        if (AgentArg(args) is not { } agent)
        {
            return UnknownAgent(args);
        }

        var symbol = StringArg(args, "rootOid") ?? "1.3.6.1.2.1";
        if (!_mibs.TryResolve(symbol, out var root))
        {
            return Unresolved("/rootOid", symbol);
        }

        var max = Math.Clamp(IntArg(args, "max") ?? DefaultWalk, 1, TableWalker.MaxRows);
        if (agent.Session is not { } session)
        {
            return ConnectorMessage.Of(SnmpMessages.SecretMissing, ("secret", agent.ConfigError));
        }

        try
        {
            var walked = await Context.Gate.RunAsync(CommandPriority.Normal, c => TableWalker.WalkAsync(_client, session, [root], null, c), ct)
                .ConfigureAwait(false);
            var varbinds = walked[root].Take(max).Select(v => new SnmpVarbind(root + "." + v.Key, v.Value)).ToList();
            return ConnectorMessage.Of(SnmpMessages.WalkResult, ("agentId", agent.Agent.Id), ("rootOid", _mibs.NameOf(root)), ("count", varbinds.Count),
                ("truncated", walked[root].Count > max), ("values", Describe(varbinds)));
        }
        catch (SnmpRequestException ex)
        {
            return Failure(agent, ex);
        }
    }

    private async ValueTask<Result<ConnectorMessage>> SetAsync(JsonElement args, CancellationToken ct)
    {
        if (AgentArg(args) is not { } agent)
        {
            return UnknownAgent(args);
        }

        var symbol = StringArg(args, "oid");
        if (symbol is null)
        {
            return CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/oid")]);
        }

        if (!_mibs.TryResolve(symbol, out var oid))
        {
            return Unresolved("/oid", symbol);
        }

        var type = StringArg(args, "type");
        if (type is null || !_setTypes.Contains(type))
        {
            return CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("/type", string.Join(" | ", _setTypes))]);
        }

        var text = args.TryGetProperty("value", out var raw) ? raw.ValueKind == JsonValueKind.String ? raw.GetString() : raw.GetRawText() : null;
        var valueType = Enum.Parse<SnmpValueType>(type == "Unsigned32" ? "Gauge32" : type);
        if (text is null || SnmpCodec.Parse(valueType, text) is not { } value)
        {
            return CommonErrors.ValidationFailed([FieldError.Create("/value", ErrorCode.FromTrusted(InvalidValueCode), ("type", type))]);
        }

        // Audit trail: who triggered it is recorded by the API (operate permission); the connector logs what was written.
        var name = _mibs.NameOf(oid);
        SnmpLog.DiagnosticSet(Logger, agent.Agent.Id, name, type, text);
        return await RequestAsync(agent, SnmpRequest.Set([new SnmpVarbind(oid, value)]), response => ConnectorMessage.Of(SnmpMessages.SetResult,
            ("agentId", agent.Agent.Id), ("oid", name), ("status", SnmpErrorStatus.Name(response.ErrorStatus)), ("values", Describe(response.Varbinds))), ct)
            .ConfigureAwait(false);
    }

    private Result<ConnectorMessage> ImportMib(JsonElement args)
    {
        var text = StringArg(args, "text");
        if (string.IsNullOrWhiteSpace(text))
        {
            return CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/text")]);
        }

        // Parsed with the site MIBs already in the settings, so its imports resolve; adding it to the settings is the UI's (draft).
        MibRepository.Create([.. _settings.Mibs.Select(m => m.Text), text], out var imports);
        var result = imports[^1];
        foreach (var module in result.Modules)
        {
            SnmpLog.MibImported(Logger, module, result.Objects, result.Problems.Count);
        }

        return ConnectorMessage.Of(SnmpMessages.ImportMibResult, ("modules", string.Join(", ", result.Modules)), ("objects", result.Objects),
            ("notifications", result.Notifications), ("errors", result.HasErrors), ("missingModules", string.Join(", ", result.MissingModules)),
            ("problems", string.Join("\n", result.Problems.Take(50).Select(p => (p.Error ? "error " : "warning ") + p))));
    }

    private Result<ConnectorMessage> Lookup(JsonElement args)
    {
        var symbol = StringArg(args, "nameOrOid");
        if (string.IsNullOrWhiteSpace(symbol))
        {
            return CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/nameOrOid")]);
        }

        if (!_mibs.TryResolve(symbol, out var oid) || _mibs.Lookup(oid, out var suffix) is not { } node)
        {
            return Unresolved("/nameOrOid", symbol);
        }

        var type = _mibs.TypeOf(node);
        var enums = type?.Enums is { } values ? string.Join(", ", values.OrderBy(e => e.Key).Select(e => e.Value + "(" + e.Key.ToString(CultureInfo.InvariantCulture) + ")")) : null;
        var table = _mibs.TableOf(node);
        var description = node.Description is { Length: > 1000 } d ? d[..1000] + "…" : node.Description;
        return ConnectorMessage.Of(SnmpMessages.LookupResult, ("name", node.FullName + (suffix.Length > 0 ? "." + suffix : string.Empty)), ("oid", oid),
            ("kind", node.Kind.ToString()), ("syntax", type?.BaseType), ("textualConvention", type?.TextualConvention), ("enums", enums),
            ("access", node.Access), ("units", node.Units), ("index", table is null ? null : string.Join(", ", table.Index.Select(i => i.Name))),
            ("description", description));
    }

    private ConnectorMessage Stats()
    {
        var text = new StringBuilder();
        lock (_stateLock)
        {
            foreach (var runtime in _agents.Values)
            {
                text.Append(CultureInfo.InvariantCulture,
                    $"{runtime.Agent.Id}: {runtime.State}, polls {runtime.Polls}, failures {runtime.Failures}, requests/poll {runtime.LastRequests}, ")
                    .Append(CultureInfo.InvariantCulture, $"last poll {runtime.LastPollDuration.TotalMilliseconds:0} ms, unsupported OIDs {runtime.Poller?.Unsupported.Count ?? 0}")
                    .Append(runtime.LastError is { } error ? ", last error: " + error : string.Empty).Append('\n');
            }
        }

        var traps = TrapCounters;
        var sources = string.Join(", ", traps.BySource.OrderByDescending(s => s.Value).Take(20).Select(s => s.Key + " " + s.Value.ToString(CultureInfo.InvariantCulture)));
        var client = _client.Stats;
        return ConnectorMessage.Of(SnmpMessages.StatsResult, ("agents", text.ToString().TrimEnd()), ("requests", client?.Requests), ("timeouts", client?.Timeouts),
            ("undecodable", client?.Undecodable), ("pollsSkipped", SkippedPolls), ("trapsReceived", Interlocked.Read(ref traps.Received)),
            ("trapsMapped", Interlocked.Read(ref traps.Mapped)), ("trapsUnmapped", Interlocked.Read(ref traps.Unmapped)),
            ("trapsUnknownSource", Interlocked.Read(ref traps.UnknownSources)), ("trapsBadCommunity", Interlocked.Read(ref traps.BadCommunity)),
            ("trapsUndecodable", Interlocked.Read(ref traps.Undecodable)), ("informsAcknowledged", Interlocked.Read(ref traps.Acknowledged)),
            ("informDuplicates", Interlocked.Read(ref traps.Duplicates)), ("trapsBySource", sources));
    }

    private async ValueTask<Result<ConnectorMessage>> RequestAsync(AgentRuntime agent, SnmpRequest request, Func<SnmpResponse, ConnectorMessage> describe,
        CancellationToken ct)
    {
        if (agent.Session is not { } session)
        {
            return ConnectorMessage.Of(SnmpMessages.SecretMissing, ("secret", agent.ConfigError));
        }

        try
        {
            var response = await Context.Gate.RunAsync(CommandPriority.Normal, c => _client.SendAsync(session, request, c), ct).ConfigureAwait(false);
            return describe(response);
        }
        catch (SnmpRequestException ex)
        {
            return Failure(agent, ex);
        }
    }

    private static ConnectorMessage Failure(AgentRuntime agent, SnmpRequestException ex) =>
        ex.Failure == SnmpFailure.Authentication
            ? ConnectorMessage.Of(SnmpMessages.AuthenticationFailed, ("agent", agent.Agent.Id))
            : ConnectorMessage.Of(SnmpMessages.AgentUnreachable, ("agent", agent.Agent.Id));

    /// <summary>Varbinds as <c>MODULE::name.suffix = label (value) [type]</c> lines.</summary>
    private string Describe(IEnumerable<SnmpVarbind> varbinds)
    {
        var text = new StringBuilder();
        foreach (var varbind in varbinds)
        {
            var value = varbind.Value;
            var label = value.Number is { } n && _mibs.Lookup(varbind.Oid, out _) is { } node && _mibs.TypeOf(node)?.Enums is { } enums
                && enums.TryGetValue((long)n, out var l)
                ? l + " (" + value.Text + ")"
                : value.Text;
            text.Append(_mibs.NameOf(varbind.Oid)).Append(" = ").Append(label).Append(" [").Append(value.Type).Append("]\n");
        }

        return text.ToString().TrimEnd();
    }

    private AgentRuntime? AgentArg(JsonElement args) => StringArg(args, "agentId") is { } id ? _agents.GetValueOrDefault(id) : null;

    private static string? StringArg(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? IntArg(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value) && value.TryGetInt32(out var n) ? n : null;

    private static Result<ConnectorMessage> UnknownAgent(JsonElement args) =>
        StringArg(args, "agentId") is { } id
            ? CommonErrors.ValidationFailed([FieldError.Create("/agentId", ErrorCode.FromTrusted(UnknownAgentCode), ("agentId", id))])
            : CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/agentId")]);

    private static Result<ConnectorMessage> Unresolved(string path, string symbol) =>
        CommonErrors.ValidationFailed([FieldError.Create(path, ErrorCode.FromTrusted(OidUnresolvedCode), ("oid", symbol))]);
}
