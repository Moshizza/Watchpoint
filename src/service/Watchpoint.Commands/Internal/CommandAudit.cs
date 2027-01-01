using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Commands.Internal;

/// <summary>
/// The commands in the audit trail (spec CMD §6.1): <c>commands.requested</c>, <c>rejected</c>, <c>approved</c> and <c>cancelled</c>.
/// The callers are partition workers and requests: they only put a record in a queue, and one task writes it. The id of an audit record
/// is the one of the log record it is made from, so what a replay or a new owner of the partition writes again is stored once (AUD §5).
/// </summary>
internal sealed class CommandAudit : ICommandAuditStatistics, IAsyncDisposable
{
    /// <summary>A group of more devices is audited with their number only.</summary>
    public const int MaxDevices = 1_000;

    /// <summary>How long refusals of waiting commands of one group are gathered into one record.</summary>
    public static readonly TimeSpan GatherTime = TimeSpan.FromSeconds(10);

    private const int MaxReason = 500;
    private static readonly TimeSpan _firstRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _lastRetry = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time;
    private readonly ILogger<CommandAudit> _logger;
    private readonly IAuditSink? _sink;
    private readonly IUserNames? _names;
    private readonly Channel<(AuditRecord Record, DateTimeOffset At)> _queue;
    private readonly Dictionary<(CommandId Group, string Code), Gathered> _gathered = [];
    private readonly CancellationTokenSource _closing = new();
    private readonly Task _loop;
    private long _writingSince;
    private long _lost;
    private int _disposed;

    public CommandAudit(TimeProvider time, ILogger<CommandAudit> logger, IAuditSink? sink = null, IUserNames? names = null, int capacity = 10_000)
    {
        _time = time;
        _logger = logger;
        _sink = sink;
        _names = names;
        _queue = Channel.CreateBounded<(AuditRecord, DateTimeOffset)>(new BoundedChannelOptions(capacity) { SingleReader = true });
        _loop = sink is null ? Task.CompletedTask : Task.Run(() => WriteAllAsync(sink));
    }

    public CommandAuditBacklog Read()
    {
        var since = Interlocked.Read(ref _writingSince);
        return new CommandAuditBacklog(_queue.Reader.Count + (since == 0 ? 0 : 1), since == 0 ? null : new DateTimeOffset(since, TimeSpan.Zero), Interlocked.Read(ref _lost));
    }

    /// <summary>A command was recorded. The children of a group are in the record of the group.</summary>
    public void Requested(Command command, LogEnvelope source) => Guard(() =>
    {
        if (command.GroupId is not null)
        {
            return;
        }

        var details = About(command.Path, command.EffectiveRisk, command.Arguments, command.Issuer);
        if (command.Approval is not null)
        {
            details["needsApproval"] = true;
        }

        Add("requested", AuditOutcome.Success, ActorOf(command.Issuer), Objects(command.Issuer, [command.Target]), command.Reason, details, Severity(command.EffectiveRisk), command.Id, source);
    });

    /// <summary>A request was refused. The refused children of a group are in <see cref="ChildrenRefused"/>.</summary>
    public void Refused(CommandRejectedBody refused, LogEnvelope source) => Guard(() =>
    {
        if (refused.GroupId is not null)
        {
            return;
        }

        var details = Refusal(refused.Path!.Value, refused.Error.Code, refused.Issuer);
        Add("rejected", AuditOutcome.Denied, ActorOf(refused.Issuer), Objects(refused.Issuer, source.Dev is { } device ? [device] : []), refused.Reason, details,
            AuditSeverity.Sensitive, refused.Id, source);
    });

    /// <summary>A recorded command was approved, rejected or cancelled; every other change stays in the history.</summary>
    /// <param name="command">The command after the change.</param>
    /// <param name="source">The record of the change.</param>
    /// <param name="codec">Reads it.</param>
    /// <param name="replay">Whether the partition replays.</param>
    public void Changed(Command command, LogRecord source, CommandRecordCodec codec, bool replay) => Guard(() =>
    {
        switch (source.Envelope.Kind)
        {
            case CommandRecordKinds.Approved:
                var approved = codec.Body<CommandApprovalBody>(source);
                Decided("approved", AuditOutcome.Success, UserActor(approved.By), approved.Reason, null, Severity(command.EffectiveRisk));
                break;
            case CommandRecordKinds.ApprovalRejected:
                var refused = codec.Body<CommandApprovalBody>(source);
                Decided("rejected", AuditOutcome.Denied, UserActor(refused.By), refused.Reason, "commands.approval.rejected", AuditSeverity.Sensitive);
                break;
            case CommandRecordKinds.Cancelled:
                var cancelled = codec.Body<CommandByBody>(source);
                Decided("cancelled", AuditOutcome.Success, cancelled.Issuer is { } issuer ? ActorOf(issuer) : cancelled.By is { } by ? UserActor(by) : ActorOf(null),
                    null, null, Severity(command.EffectiveRisk));
                break;
            case CommandRecordKinds.Rejected:
                // Nobody approved it in time, or a right was lost while it waited: the service ends it.
                var code = codec.Body<CommandRejectedBody>(source).Error.Code;
                if (command.GroupId is { } group)
                {
                    Gather(group, code, command, replay);
                    break;
                }

                Decided("rejected", AuditOutcome.Denied, ActorOf(null), null, code, AuditSeverity.Sensitive);
                break;
            default:
                break;
        }

        void Decided(string verb, AuditOutcome outcome, AuditActor actor, string? reason, string? code, AuditSeverity severity)
        {
            var details = Waited(command, code);
            details["group"] = command.GroupId?.Value.ToString("D");
            details["approvedBy"] = command.Approval?.ApprovedBy is { } by && by.Value != actor.Id ? by.Value.ToString("D") : null;
            Add(verb, outcome, actor, [Device(command.Target)], reason, details, severity, command.Id, source.Envelope);
        }
    });

    /// <summary>A group was recorded and its children are requested.</summary>
    public void GroupRequested(Groups.GroupRequest group) => Guard(() =>
    {
        var request = group.Request;
        var details = About(request.Path, group.Risk, group.Arguments, request.Issuer);
        details["count"] = group.Targets.Count;
        details["retryOf"] = group.RetryOf?.Value.ToString("D");
        Add(new AuditRecord(new AuditAction("commands.requested"), AuditOutcome.Success, ActorOf(request.Issuer), Objects(request.Issuer, group.Targets), Short(request.Reason),
            Json(details), Severity(group.Risk), group.Id.Value, group.RequestedAt, group.Id.Value));
    });

    /// <summary>A group was refused as a whole: there is no group.</summary>
    public void GroupRefused(CommandRequest request, IReadOnlyList<DeviceId> targets, string code, DateTimeOffset at) => Guard(() =>
        Add(Several(request, targets, code, null, at, Guid.CreateVersion7(at))));

    /// <summary>The children of a recorded group that were refused for one reason.</summary>
    public void ChildrenRefused(CommandId group, CommandRequest request, IReadOnlyList<DeviceId> targets, string code, DateTimeOffset at) => Guard(() =>
        Add(Several(request, targets, code, group, at, new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{group.Value:N}|{code}")).AsSpan(0, 16)))));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return; // the container knows it under two names
        }

        List<Gathered> open;
        lock (_gathered)
        {
            open = [.. _gathered.Values];
        }

        open.ForEach(g => Flush(g));
        _queue.Writer.TryComplete();
        await _closing.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        _closing.Dispose();
    }

    private static AuditSeverity Severity(Risk? risk) => risk switch
    {
        Risk.Critical => AuditSeverity.Critical,
        Risk.Sensitive => AuditSeverity.Sensitive,
        _ => AuditSeverity.Normal,
    };

    private static AuditObjectRef Device(DeviceId id) => new("device", id.Value);

    private static List<AuditObjectRef> Objects(CommandIssuer? issuer, IReadOnlyList<DeviceId> devices)
    {
        List<AuditObjectRef> objects = devices.Count > MaxDevices ? [] : [.. devices.Select(Device)];
        if (issuer is CommandIssuer.AlarmAction alarm)
        {
            objects.Add(new AuditObjectRef("alarm", alarm.AlarmId.Value));
        }

        return objects;
    }

    /// <summary>
    /// What was asked. MOD marks no parameter of a command as personal or secret, so a value is written only when its type cannot hold a
    /// name or a text: a number, yes or no, a duration, a choice. Of any other parameter only that it was given.
    /// </summary>
    private static JsonObject About(CommandPath path, Risk? risk, IReadOnlyDictionary<string, WpValue>? arguments, CommandIssuer? issuer)
    {
        var shown = new JsonObject();
        var withheld = new JsonArray();
        foreach (var (name, value) in (arguments ?? new Dictionary<string, WpValue>()).OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            if (value.Kind is WpValueKind.Bool or WpValueKind.Int or WpValueKind.Decimal or WpValueKind.Enum or WpValueKind.Duration)
            {
                shown[name] = Shown(value);
            }
            else if (!value.IsNull)
            {
                withheld.Add(name);
            }
        }

        return new JsonObject
        {
            ["path"] = path.Value,
            ["risk"] = risk?.ToString(),
            ["arguments"] = shown.Count == 0 ? null : shown,
            ["withheld"] = withheld.Count == 0 ? null : withheld,
            ["runsAs"] = RunsAs(issuer),
            ["run"] = RunOf(issuer),
        };
    }

    private static JsonValue Shown(WpValue value) => value.Kind switch
    {
        WpValueKind.Bool => JsonValue.Create(value.AsBool()),
        WpValueKind.Int => JsonValue.Create(value.AsInt()),
        WpValueKind.Decimal => JsonValue.Create(value.AsDecimal()),
        WpValueKind.Duration => JsonValue.Create(System.Xml.XmlConvert.ToString(value.AsDuration())),
        _ => JsonValue.Create(value.AsEnum()),
    };

    private static JsonObject Refusal(CommandPath path, string code, CommandIssuer? issuer) =>
        new() { ["code"] = code, ["path"] = path.Value, ["runsAs"] = RunsAs(issuer), ["run"] = RunOf(issuer) };

    private static JsonObject Waited(Command command, string? code) => new()
    {
        ["code"] = code,
        ["path"] = command.Path.Value,
        ["risk"] = command.EffectiveRisk.ToString(),
        ["requestedBy"] = command.Issuer.Identity.Value.ToString("D"),
    };

    /// <summary>The identity whose rights a script, an automation or an alarm action uses.</summary>
    private static string? RunsAs(CommandIssuer? issuer) => issuer is null or CommandIssuer.User ? null : issuer.Identity.Value.ToString("D");

    /// <summary>The run of a script.</summary>
    private static string? RunOf(CommandIssuer? issuer) => (issuer as CommandIssuer.Script)?.RunId?.Value.ToString("D");

    private static JsonElement Json(JsonObject details)
    {
        foreach (var name in details.Where(d => d.Value is null).Select(d => d.Key).ToList())
        {
            details.Remove(name);
        }

        return JsonSerializer.SerializeToElement(details);
    }

    /// <summary>A reason that was refused for its length is not stored whole.</summary>
    private static string? Short(string? reason) => reason is { Length: > MaxReason } ? reason[..MaxReason] : reason;

    private AuditActor UserActor(UserId id) => AuditActor.User(id.Value, _names?.NameOf(id) ?? id.Value.ToString("D"));

    /// <summary>Who an issuer is in the audit trail.</summary>
    /// <param name="issuer">The issuer.</param>
    /// <returns>The actor.</returns>
    public AuditActor ActorOf(CommandIssuer? issuer) => issuer switch
    {
        CommandIssuer.User u => UserActor(u.UserId) with { Client = Enum.Parse<AuditClientKind>(u.ClientKind.ToString()), Workstation = u.WorkstationId },
        CommandIssuer.Automation a => Of(ActorKind.Automation, a.AutomationId.Value),
        CommandIssuer.Script s => Of(ActorKind.Script, s.ScriptId.Value),
        CommandIssuer.AlarmAction a => Of(ActorKind.AlarmAction, a.RuleId.Value),
        CommandIssuer.Federation f => AuditActor.Federated(f.IdentityId.Value, f.RemoteUser, "federation link " + f.LinkId.Value.ToString("D")),
        _ => AuditActor.System("commands"),
    };

    private static AuditActor Of(ActorKind kind, Guid id) => new(kind, id, id.ToString("D"), null, null, null, null);

    private AuditRecord Several(CommandRequest request, IReadOnlyList<DeviceId> targets, string code, CommandId? group, DateTimeOffset at, Guid id)
    {
        var details = Refusal(request.Path, code, request.Issuer);
        details["group"] = group?.Value.ToString("D");
        details["count"] = targets.Count;
        return new AuditRecord(new AuditAction("commands.rejected"), AuditOutcome.Denied, ActorOf(request.Issuer), Objects(request.Issuer, targets), Short(request.Reason),
            Json(details), AuditSeverity.Sensitive, group?.Value, at, id);
    }

    private void Add(string verb, AuditOutcome outcome, AuditActor actor, IReadOnlyList<AuditObjectRef> objects, string? reason, JsonObject details, AuditSeverity severity,
        CommandId command, LogEnvelope source) =>
        Add(new AuditRecord(new AuditAction("commands." + verb), outcome, actor, objects, Short(reason), Json(details), severity, command.Value, source.Ts, source.Id));

    private void Add(AuditRecord record)
    {
        if (_sink is not null && !_queue.Writer.TryWrite((record, _time.GetUtcNow())))
        {
            Lost(record.Action.Value);
        }
    }

    /// <summary>
    /// When the time to approve a group is over, or its requester loses a right, all its waiting commands end at almost the same moment:
    /// one record with their number. It has no log record of its own to be made from again, so a replay writes none.
    /// </summary>
    private void Gather(CommandId group, string code, Command command, bool replay)
    {
        if (replay || _sink is null)
        {
            return;
        }

        lock (_gathered)
        {
            if (!_gathered.TryGetValue((group, code), out var gathered))
            {
                gathered = new Gathered(group, code, command, _time.GetUtcNow());
                _gathered[(group, code)] = gathered;
                gathered.Timer = _time.CreateTimer(_ => Flush(gathered), null, GatherTime, Timeout.InfiniteTimeSpan);
            }

            gathered.Devices.Add(command.Target);
        }
    }

    private void Flush(Gathered gathered)
    {
        lock (_gathered)
        {
            if (!_gathered.Remove((gathered.Group, gathered.Code)))
            {
                return;
            }
        }

        gathered.Timer?.Dispose();
        Guard(() =>
        {
            var details = Waited(gathered.First, gathered.Code);
            details["group"] = gathered.Group.Value.ToString("D");
            details["count"] = gathered.Devices.Count;
            Add(new AuditRecord(new AuditAction("commands.rejected"), AuditOutcome.Denied, ActorOf(null), Objects(null, gathered.Devices), null, Json(details),
                AuditSeverity.Sensitive, gathered.Group.Value, gathered.At, Guid.CreateVersion7(gathered.At)));
        });
    }

    /// <summary>The audit never stops a command, whatever goes wrong here.</summary>
    private void Guard(Action record)
    {
        try
        {
            record();
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _lost);
            CommandsLog.AuditFailed(_logger, ex);
        }
    }

    private void Lost(string action)
    {
        var lost = Interlocked.Increment(ref _lost);
        if (lost % 1_000 == 1)
        {
            CommandsLog.AuditLost(_logger, action, lost);
        }
    }

    private async Task WriteAllAsync(IAuditSink sink)
    {
        await foreach (var (record, at) in _queue.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            Interlocked.Exchange(ref _writingSince, at.UtcTicks);
            await WriteAsync(sink, record).ConfigureAwait(false);
            Interlocked.Exchange(ref _writingSince, 0);
        }
    }

    /// <summary>Tries until the audit takes the record; when the service stops, once more.</summary>
    private async Task WriteAsync(IAuditSink sink, AuditRecord record)
    {
        for (var delay = _firstRetry; ; delay = delay * 2 < _lastRetry ? delay * 2 : _lastRetry)
        {
            try
            {
                await sink.WriteAsync(record, CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                if (_closing.IsCancellationRequested)
                {
                    Lost(record.Action.Value);
                    return;
                }

                CommandsLog.AuditFailed(_logger, ex);
            }

            await Task.Delay(delay, _time, _closing.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private sealed class Gathered(CommandId group, string code, Command first, DateTimeOffset at)
    {
        public CommandId Group => group;

        public string Code => code;

        public Command First => first;

        public DateTimeOffset At => at;

        public List<DeviceId> Devices { get; } = [];

        public ITimer? Timer { get; set; }
    }
}
