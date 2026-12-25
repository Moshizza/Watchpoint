using System.Collections.Concurrent;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Commands.Internal;

/// <summary>
/// The command service (spec CMD §5–§6). Requests are validated in the order of CMD §5, then recorded in the target's
/// partition by posted work, so every update of one command (request, cancel, approval, expiry, dispatch outcomes) is
/// serialised by the partition worker. Queues, dispatch and timeouts (T2.02), verification and group coordination
/// (T2.03) build on the records and the pending store.
/// </summary>
internal sealed class CommandService(
    CommandValidator validator,
    CommandProcessor processor,
    CommandDirectory directory,
    ICommandPartitions partitions,
    CommandRecordCodec codec,
    IRegistryReader registry,
    ITypeCatalog types,
    IValueValidator values,
    ICommandAuthorizer authorizer,
    StepUpGuard stepUp,
    TimeProvider time,
    CommandMetrics metrics,
    Groups.GroupCommandCoordinator groups,
    Groups.GroupClientKeys groupKeys,
    CommandRights rights,
    CommandAudit audit) : ICommandService
{
    private const int ListCursorVersion = 1;

    private readonly ConcurrentDictionary<CommandId, CommandAccepted> _groups = InitGroups(processor, groups);

    /// <summary>By client key: a group whose record was sent to the log and whose children were not requested, because the log stopped answering in between.</summary>
    private readonly ConcurrentDictionary<(UserId Identity, string Key), CommandId> _unstarted = new();

    public async Task<Result<CommandAccepted>> RequestAsync(CommandRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Target);
        ArgumentNullException.ThrowIfNull(request.Issuer);
        var now = time.UtcNowMs();
        if (request.ClientCommandId is { Length: > CommandsOptions.MaxClientCommandIdLength })
        {
            return CommonErrors.ValidationFailed([CommonErrors.TooLongAt("/clientCommandId", CommandsOptions.MaxClientCommandIdLength)]);
        }

        return request.Target switch
        {
            CommandTargetSpec.Device one => await RequestOneAsync(request, one.Id, null, now, ct).ConfigureAwait(false),
            CommandTargetSpec.Devices many => await RequestGroupAsync(request, many.Ids, now, null, ct).ConfigureAwait(false),
            CommandTargetSpec.Selector selector => await RequestGroupAsync(request, Select(selector.Query, request.Issuer), now, null, ct).ConfigureAwait(false),
            _ => throw new ArgumentException("Unknown target.", nameof(request)),
        };
    }

    public async Task<Result> CancelAsync(CommandId id, CommandIssuer actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (directory.Find(id, time.GetUtcNow()) is not { } known)
        {
            return CommandErrors.CommandNotFound(id);
        }

        var partition = Partitioning.Of(known.Target);
        return await partitions.RunAsync(partition, emitter =>
        {
            if (processor.Find(partition, id) is not { State: CommandState.Queued or CommandState.AwaitingApproval } command)
            {
                return Result.Failure(CommandErrors.CancelTooLate(processor.Find(partition, id)?.State ?? known.State));
            }

            emitter.Emit(codec.Envelope(CommandRecordKinds.Cancelled, command, new CommandByBody(id, actor.Identity, actor), emitter.Now));
            return Result.Success();
        }, ct).ConfigureAwait(false);
    }

    public Task<Result> ApproveAsync(CommandId id, UserId approver, SessionId session, CancellationToken ct) =>
        DecideAsync(id, approver, approve: true, reason: null, ct);

    public Task<Result> RejectAsync(CommandId id, UserId approver, string reason, CancellationToken ct)
    {
        if (CommandValidator.CheckReason(reason, required: true) is { } reasonError)
        {
            return Task.FromResult(Result.Failure(reasonError));
        }

        return DecideAsync(id, approver, approve: false, reason, ct);
    }

    public Result<CommandGroup> GetGroup(CommandId id) => groups.View(id) is { } group ? group : CommandErrors.CommandNotFound(id);

    public async Task<Result<CommandAccepted>> RetryFailedAsync(CommandId id, CommandIssuer issuer, string? reason, string? stepUpToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        if (groups.Find(id) is not { } group)
        {
            return CommandErrors.CommandNotFound(id);
        }

        var failed = groups.FailedTargets(id);
        if (failed.Count == 0)
        {
            return CommandErrors.NothingToRetry();
        }

        var retry = group.Request with
        {
            Target = new CommandTargetSpec.Devices(failed),
            Issuer = issuer,
            Reason = reason ?? group.Request.Reason,
            StepUpToken = stepUpToken,
            ClientCommandId = null,
            NotBefore = null,
        };
        return await RequestGroupAsync(retry, failed, time.UtcNowMs(), id, ct).ConfigureAwait(false);
    }

    public Result<Command> Get(CommandId id) =>
        directory.Find(id, time.GetUtcNow()) is { } command ? command : CommandErrors.CommandNotFound(id);

    public Result<Page<Command>> List(CommandListQuery query, PageRequest page)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        (DateTimeOffset At, Guid Id)? after = null;
        if (page.Cursor is { } cursor)
        {
            if (!CursorCodec.Decode(cursor, ListCursorVersion).TryGetValue(out var decoded, out var error))
            {
                return error;
            }

            if (decoded.KeyValues is not [{ ValueKind: System.Text.Json.JsonValueKind.Number } ticks])
            {
                return CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("/query/cursor", "cursor")]);
            }

            after = (new DateTimeOffset(ticks.GetInt64(), TimeSpan.Zero), decoded.LastId);
        }

        // Newest first; the cursor is the last (requestedAt, id) returned.
        var items = directory.All(time.GetUtcNow())
            .Where(query.Matches)
            .Where(c => after is not { } a || c.RequestedAt < a.At || (c.RequestedAt == a.At && c.Id.Value.CompareTo(a.Id) < 0))
            .OrderByDescending(c => c.RequestedAt).ThenByDescending(c => c.Id.Value)
            .Take(page.Limit + 1)
            .ToList();
        string? next = null;
        if (items.Count > page.Limit)
        {
            items.RemoveAt(items.Count - 1);
            var last = items[^1];
            next = CursorCodec.Encode(ListCursorVersion, [last.RequestedAt.UtcTicks], last.Id.Value);
        }

        return new Page<Command>(items, next);
    }

    public IReadOnlyList<AvailableCommand> GetAvailable(DeviceId device, CommandIssuer who)
    {
        ArgumentNullException.ThrowIfNull(who);
        if (!registry.GetDevice(device).TryGetValue(out var target, out _) || !target.Enabled || target.Orphaned
            || !types.Get(target.Type).TryGetValue(out var type, out _))
        {
            return [];
        }

        var now = time.GetUtcNow();
        var available = new List<AvailableCommand>();
        foreach (var definition in type.Commands.Values.OrderBy(d => d.Path.Value, StringComparer.Ordinal))
        {
            if (target.UnsupportedCaps.Contains(definition.Path.Capability))
            {
                continue;
            }

            var decision = authorizer.Authorize(who, target, definition, definition.Risk, new Dictionary<string, WpValue>(), now);
            if (!decision.Allowed
                || (who is CommandIssuer.User user && decision.Constraints.AllowedClientKinds is { } kinds && !kinds.Contains(user.ClientKind)))
            {
                continue;
            }

            var constraints = decision.Constraints;
            available.Add(new AvailableCommand(
                definition.Path,
                definition.Parameters,
                definition.Risk,
                RequiresReason: definition.Risk == Risk.Critical || constraints.ReasonRequired,
                RequiresStepUp: who is CommandIssuer.User && validator.RequiresStepUp(definition.Risk, constraints),
                RequiresApproval: constraints.ApprovalRequired,
                definition.Batchable,
                ByArgument(who, target, definition, now)));
        }

        return available;
    }

    // CMD §5 step 5: the values that raise the risk, each with what the request would then require. The request is checked again.
    private List<ArgumentRequirement> ByArgument(CommandIssuer who, Device target, CommandDefinition definition, DateTimeOffset now)
    {
        var raised = new List<ArgumentRequirement>();
        foreach (var (argument, values) in definition.RiskByArgument.OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            foreach (var (value, risk) in values.OrderBy(v => v.Key, StringComparer.Ordinal))
            {
                if (risk <= definition.Risk)
                {
                    continue;
                }

                var arguments = new Dictionary<string, WpValue> { [argument] = WpValue.Enum(value) };
                var decision = authorizer.Authorize(who, target, definition, risk, arguments, now);
                if (decision.Allowed)
                {
                    var constraints = decision.Constraints;
                    raised.Add(new ArgumentRequirement(argument, value, risk,
                        RequiresReason: risk == Risk.Critical || constraints.ReasonRequired,
                        RequiresStepUp: who is CommandIssuer.User && validator.RequiresStepUp(risk, constraints),
                        RequiresApproval: constraints.ApprovalRequired));
                }
            }
        }

        return raised;
    }

    private async Task<Result<CommandAccepted>> RequestOneAsync(CommandRequest request, DeviceId target, GroupDecision? group, DateTimeOffset now, CancellationToken ct)
    {
        var path = request.Path.Value;

        // Step 1: an idempotent repeat returns the existing command and writes nothing; the key with another content is refused.
        var key = group is null ? request.ClientCommandId : null;
        var content = key is null ? null : Groups.GroupClientKeys.ContentOf(request);
        if (key is not null && Duplicate(request.Issuer.Identity, key, content!, now) is { } existing)
        {
            metrics.Request(path, existing.IsSuccess ? "duplicate" : "rejected");
            return existing;
        }

        var id = CommandId.New();
        var validation = validator.Validate(request, id, target, now, group);
        var outcome = await partitions.RunAsync<Result<CommandAccepted>>(Partitioning.Of(target), emitter =>
        {
            if (validation.Command is not { } command)
            {
                var body = new CommandRejectedBody(id, CommandRecordCodec.ToRecord(validation.Error!), request.Path, request.Issuer, request.Reason, group?.GroupId);
                emitter.Emit(codec.Rejection(body, target, request.Correlation, now));

                // The refused request keeps its id for traceability (CMD §11): it is in the error's arguments.
                return validation.Error!.WithArg("commandId", id.Value);
            }

            if (key is not null && directory.Reserve(request.Issuer.Identity, key, id, now, content) is { } holder)
            {
                return Repeated(holder, content!);
            }

            // command.requested and the first state record in one batch (CMD §6).
            emitter.Emit(codec.Envelope(CommandRecordKinds.Requested, command, command, now));
            var state = validation.RequiresApproval ? CommandState.AwaitingApproval : CommandState.Queued;
            emitter.Emit(validation.RequiresApproval
                ? codec.Envelope(CommandRecordKinds.AwaitingApproval, command, new CommandAwaitingApprovalBody(id, command.Approval!.RequestExpiresAt), now)
                : codec.Envelope(CommandRecordKinds.Queued, command, new CommandQueuedBody(id, command.Priority), now));
            return new CommandAccepted(id, false, state, 1);
        }, ct).ConfigureAwait(false);

        metrics.Request(path, !outcome.IsSuccess ? "rejected" : outcome.Value.Id == id ? "accepted" : "duplicate");
        return outcome;
    }

    /// <summary>
    /// A group (CMD §10): the group's risk is one level above the highest child risk, and the reason and step-up are
    /// decided once for the group — a failure rejects the whole request and creates no child. Each child is then
    /// validated and recorded on its own (a refused child is rejected, the others continue). The group is recorded first
    /// (<c>commandGroup.requested</c> in <c>WP_SYS</c>); the coordinator then follows its children.
    /// </summary>
    private async Task<Result<CommandAccepted>> RequestGroupAsync(CommandRequest request, IReadOnlyList<DeviceId> targets, DateTimeOffset now, CommandId? retryOf,
        CancellationToken ct)
    {
        var path = request.Path.Value;
        var distinct = targets.Distinct().ToList();
        if (distinct.Count == 0)
        {
            return CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/target")]);
        }

        if (distinct.Count > CommandsOptions.MaxGroupSize)
        {
            metrics.Request(path, "rejected");
            var tooLarge = CommandErrors.GroupTooLarge(CommandsOptions.MaxGroupSize, distinct.Count);
            audit.GroupRefused(request, distinct, tooLarge.Code.Value, now);
            return tooLarge;
        }

        if (request.ClientCommandId is not { } key)
        {
            return await CreateGroupAsync(request, distinct, now, retryOf, null, ct).ConfigureAwait(false);
        }

        // An idempotent repeat returns the existing group, also after a restart or a failover: the records of WP_SYS decide,
        // and they are read up to now before the request counts as new (CMD §10).
        using var turn = await groupKeys.EnterAsync(request.Issuer.Identity, key, ct).ConfigureAwait(false);
        var content = Groups.GroupClientKeys.ContentOf(request);
        try
        {
            await groupKeys.CatchUpAsync(ct).ConfigureAwait(false);
            var entry = groupKeys.Find(request.Issuer.Identity, key);
            if (entry is not null && entry.Content == content && _unstarted.TryGetValue((request.Issuer.Identity, key), out var unstarted)
                && unstarted == entry.Group && groups.Find(unstarted) is { } recorded)
            {
                // The first attempt was recorded and then failed: this one goes on with it.
                _unstarted.TryRemove((request.Issuer.Identity, key), out _);
                return await RequestChildrenAsync(unstarted, request, recorded.Targets, now).ConfigureAwait(false);
            }

            if (Known(request.Issuer.Identity, key, content, now) is { } known)
            {
                // Another node, or this one before its restart, took the request: the rights and the step-up are checked again here.
                if (known.IsSuccess && !_groups.ContainsKey(known.Value.Id) && DecideGroup(request, distinct, now, repeat: true).Refusal is { } refusal)
                {
                    audit.GroupRefused(request, distinct, refusal.Code.Value, now);
                    known = refusal;
                }

                metrics.Request(path, known.IsSuccess ? "duplicate" : "rejected");
                return known;
            }

            return await CreateGroupAsync(request, distinct, now, retryOf, content, ct).ConfigureAwait(false);
        }
        catch (PipelineException ex)
        {
            metrics.Request(path, "rejected");
            return ex.Error;
        }
    }

    /// <summary>What a client key of a group request stands for already: the group, a refusal, or <see langword="null"/>.</summary>
    private Result<CommandAccepted>? Known(UserId identity, string key, string content, DateTimeOffset now)
    {
        if (groupKeys.Find(identity, key) is { } entry)
        {
            return entry.Content != content ? CommandErrors.GroupKeyReused()
                : _groups.TryGetValue(entry.Group, out var accepted) ? accepted
                : new CommandAccepted(entry.Group, true, directory.All(now).FirstOrDefault(c => c.GroupId == entry.Group)?.State ?? CommandState.Requested, entry.Count);
        }

        return directory.FindKey(identity, key, now) is not null ? CommandErrors.GroupKeyReused() : (Result<CommandAccepted>?)null;
    }

    /// <summary>Decides and records a new group and requests its children; <paramref name="content"/> comes with a client key.</summary>
    private async Task<Result<CommandAccepted>> CreateGroupAsync(CommandRequest request, List<DeviceId> distinct, DateTimeOffset now, CommandId? retryOf,
        string? content, CancellationToken ct)
    {
        var path = request.Path.Value;
        var (refusal, risk, arguments) = DecideGroup(request, distinct, now, repeat: false);
        if (refusal is not null)
        {
            audit.GroupRefused(request, distinct, refusal.Code.Value, now);
            metrics.Request(path, "rejected");
            return refusal;
        }

        var groupId = CommandId.New();
        // commandGroup.requested in WP_SYS, then one child per device (CMD §10).
        if (content is not null)
        {
            if (_unstarted.TryGetValue((request.Issuer.Identity, request.ClientCommandId!), out var lost))
            {
                groups.Withdraw(lost); // an earlier attempt whose record never reached the log
            }

            _unstarted[(request.Issuer.Identity, request.ClientCommandId!)] = groupId;
        }

        await groups.BeginAsync(new Groups.GroupRequest(groupId, request with { StepUpToken = null, ClientCommandId = null }, distinct, now, retryOf,
            content is null ? null : request.ClientCommandId, content, risk, arguments), content is null ? ct : CancellationToken.None).ConfigureAwait(false);
        if (content is not null)
        {
            // Another node may have recorded the same request at the same moment: the first record in the stream counts.
            await groupKeys.CatchUpAsync(CancellationToken.None).ConfigureAwait(false);
            if (groupKeys.Find(request.Issuer.Identity, request.ClientCommandId!) is { } first && first.Group != groupId)
            {
                _unstarted.TryRemove((request.Issuer.Identity, request.ClientCommandId!), out _);
                groups.Withdraw(groupId);
                metrics.Request(path, "duplicate");
                return Known(request.Issuer.Identity, request.ClientCommandId!, content, now)!.Value;
            }

            _unstarted.TryRemove((request.Issuer.Identity, request.ClientCommandId!), out _);
        }

        return await RequestChildrenAsync(groupId, request, distinct, now).ConfigureAwait(false);
    }

    /// <summary>
    /// What a group decides once for all its children: reason and step-up, on a risk one level above its highest child's (CMD §10).
    /// A <paramref name="repeat"/> creates no child that could be refused on its own: it is refused when no target is allowed any more.
    /// </summary>
    /// <returns>The refusal, or <see langword="null"/>; the risk of the group and its arguments, when a target was known.</returns>
    private (Error? Refusal, Risk? Risk, IReadOnlyDictionary<string, WpValue>? Arguments) DecideGroup(CommandRequest request, List<DeviceId> distinct, DateTimeOffset now, bool repeat)
    {
        Error? denial = null;
        var allowed = false;
        var highest = Risk.Normal;
        var constraints = CommandConstraints.None;
        IReadOnlyDictionary<string, WpValue>? read = null;
        foreach (var target in distinct)
        {
            if (validator.Resolve(target, request.Path).TryGetValue(out var resolved, out _)
                && values.ValidateArguments(resolved.Definition, request.Arguments).TryGetValue(out var arguments, out _))
            {
                var risk = resolved.Definition.EffectiveRisk(arguments);
                highest = risk > highest ? risk : highest;
                read ??= arguments;
                var decision = authorizer.Authorize(request.Issuer, resolved.Device, resolved.Definition, risk, arguments, now);
                denial ??= decision.Denial;
                if (decision.Allowed)
                {
                    allowed = true;
                    constraints = constraints with
                    {
                        ReasonRequired = constraints.ReasonRequired || decision.Constraints.ReasonRequired,
                        StepUpRequired = constraints.StepUpRequired || decision.Constraints.StepUpRequired,
                    };
                }
            }
        }

        if (repeat && !allowed && denial is not null)
        {
            return (denial, null, read);
        }

        var groupRisk = highest == Risk.Normal ? Risk.Sensitive : Risk.Critical;
        if (CommandValidator.CheckReason(request.Reason, groupRisk == Risk.Critical || constraints.ReasonRequired) is { } reasonError)
        {
            return (reasonError, groupRisk, read);
        }

        if (request.Issuer is CommandIssuer.User user && validator.RequiresStepUp(groupRisk, constraints)
            && stepUp.Consume(request.StepUpToken, user.SessionId, now) is { IsSuccess: false } stepUpFailure)
        {
            return (stepUpFailure.Error, groupRisk, read);
        }

        return (null, read is null ? null : groupRisk, read);
    }

    /// <summary>One child per device of a recorded group.</summary>
    private async Task<Result<CommandAccepted>> RequestChildrenAsync(CommandId groupId, CommandRequest request, IReadOnlyList<DeviceId> distinct, DateTimeOffset now)
    {
        // From here on the group stands and a repeat returns it: a client that goes away no longer stops its commands half way.
        var decided = new GroupDecision(groupId);
        var state = CommandState.Rejected;
        if (groups.Find(groupId) is { } group)
        {
            audit.GroupRequested(group);
        }

        var refused = new List<(DeviceId Target, string Code)>();
        foreach (var target in distinct)
        {
            var child = await RequestOneAsync(request with { ClientCommandId = null }, target, decided, now, CancellationToken.None).ConfigureAwait(false);
            if (child.IsSuccess && state != CommandState.Queued)
            {
                state = child.Value.State;
            }

            if (!child.IsSuccess)
            {
                refused.Add((target, child.Error!.Code.Value));
            }
        }

        foreach (var reason in refused.GroupBy(r => r.Code, r => r.Target))
        {
            audit.ChildrenRefused(groupId, request, [.. reason], reason.Key, now);
        }

        var result = new CommandAccepted(groupId, true, state, distinct.Count);
        _groups[groupId] = result;
        return result;
    }

    private async Task<Result> DecideAsync(CommandId id, UserId approver, bool approve, string? reason, CancellationToken ct)
    {
        if (directory.Find(id, time.GetUtcNow()) is not { } known)
        {
            return CommandErrors.CommandNotFound(id);
        }

        var partition = Partitioning.Of(known.Target);
        return await partitions.RunAsync(partition, emitter =>
        {
            var command = processor.Find(partition, id);
            if (command is not { State: CommandState.AwaitingApproval, Approval: { } approval })
            {
                return Result.Failure(CommandErrors.ApprovalNotPending(command?.State ?? known.State));
            }

            if (command.Issuer.Identity == approver)
            {
                return CommandErrors.ApprovalSelfForbidden();
            }

            if (emitter.Now >= approval.RequestExpiresAt)
            {
                return CommandErrors.ApprovalExpired();
            }

            if (!authorizer.CanApprove(approver, command, emitter.Now))
            {
                return CommonErrors.Forbidden(PermissionCode.FromTrusted("commands.approve"));
            }

            if (approve && rights.RefusalOf(command) is { } refusal)
            {
                // Nobody can approve it any more: it ends here, and the approver is told why.
                emitter.Emit(codec.Envelope(CommandRecordKinds.Rejected, command, new CommandRejectedBody(id, CommandRecordCodec.ToRecord(refusal)), emitter.Now));
                return refusal;
            }

            var kind = approve ? CommandRecordKinds.Approved : CommandRecordKinds.ApprovalRejected;
            emitter.Emit(codec.Envelope(kind, command, new CommandApprovalBody(id, approver, reason), emitter.Now));
            return Result.Success();
        }, ct).ConfigureAwait(false);
    }

    /// <summary>The group coordinator follows the children the processor applies (CMD §10).</summary>
    private static ConcurrentDictionary<CommandId, CommandAccepted> InitGroups(CommandProcessor processor, Groups.GroupCommandCoordinator groups)
    {
        processor.GroupSink = groups;
        return new();
    }

    /// <summary>What the key of a single command stands for already. The key of a group counts as far as this node has read the group records.</summary>
    private Result<CommandAccepted>? Duplicate(UserId identity, string key, string content, DateTimeOffset now) =>
        directory.FindKey(identity, key, now) is { } holder ? Repeated(holder, content)
            : groupKeys.Find(identity, key) is not null ? CommandErrors.KeyReused() : (Result<CommandAccepted>?)null;

    private Result<CommandAccepted> Repeated((CommandId Id, string? Content) holder, string content) =>
        holder.Content is { } first && first != content ? CommandErrors.KeyReused() : Accepted(holder.Id);

    private CommandAccepted Accepted(CommandId existing) =>
        new(existing, false, directory.Find(existing, time.GetUtcNow())?.State ?? CommandState.Requested, 1);

    /// <summary>The devices a selector selects now (all pages), within the issuer's visible devices (CMD §10).</summary>
    private List<DeviceId> Select(DeviceQuery query, CommandIssuer issuer)
    {
        if (authorizer.VisibleDevices(issuer) is { } visible)
        {
            query = query with { Within = query.Within is { } within ? within.Where(visible.Contains).ToHashSet() : visible };
        }

        var ids = new List<DeviceId>();
        string? cursor = null;
        do
        {
            var page = registry.QueryDevices(query, new PageRequest(1_000, cursor));
            ids.AddRange(page.Items.Select(d => d.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null && ids.Count <= CommandsOptions.MaxGroupSize);

        return ids;
    }
}
