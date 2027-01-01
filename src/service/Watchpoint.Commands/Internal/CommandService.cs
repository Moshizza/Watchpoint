using System.Collections.Concurrent;
using System.Text.Json;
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
    IPartitionOperations operations,
    CommandWaiters waiters,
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

    /// <summary>How long an answer waits until this node has read what another node wrote.</summary>
    internal static readonly TimeSpan ShownWithin = TimeSpan.FromSeconds(2);

    /// <summary>How long a request with a client key waits for the keys of earlier commands, as long as for the owner of a partition.</summary>
    internal static readonly TimeSpan KeysWithin = TimeSpan.FromSeconds(5);

    /// <summary>The children of a group in one operation: at most this many, and about this many bytes.</summary>
    internal const int MaxChildrenPerOperation = 100;
    private const int MaxOperationBytes = 512 * 1024;
    private const int BytesPerChild = 2 * 1024;

    private static readonly TimeSpan _repeatChildren = TimeSpan.FromSeconds(1);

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
            CommandTargetSpec.Device one => await RequestOneAsync(request, one.Id, now, ct).ConfigureAwait(false),
            CommandTargetSpec.Devices many => await RequestGroupAsync(request, many.Ids, now, null, ct).ConfigureAwait(false),
            CommandTargetSpec.Selector selector => await RequestGroupAsync(request, Select(selector.Query, request.Issuer), now, null, ct).ConfigureAwait(false),
            _ => throw new ArgumentException("Unknown target.", nameof(request)),
        };
    }

    public async Task<Result> CancelAsync(CommandId id, CommandIssuer actor, CancellationToken ct, Guid? operation = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (directory.Find(id, time.GetUtcNow()) is not { } known)
        {
            return CommandErrors.CommandNotFound(id);
        }

        var item = new CommandOperationItem(id) { By = actor.Identity, Issuer = actor, Known = known.State };
        return (await SendAsync(known.Target, CommandOperationVerb.Cancel, item, operation, ct).ConfigureAwait(false)).TryGetValue(out var done, out var error)
            ? ToResult(done)
            : error;
    }

    public Task<Result> ApproveAsync(CommandId id, UserId approver, SessionId session, CancellationToken ct, Guid? operation = null) =>
        DecideAsync(id, approver, approve: true, reason: null, operation, ct);

    public Task<Result> RejectAsync(CommandId id, UserId approver, string reason, CancellationToken ct, Guid? operation = null)
    {
        if (CommandValidator.CheckReason(reason, required: true) is { } reasonError)
        {
            return Task.FromResult(Result.Failure(reasonError));
        }

        return DecideAsync(id, approver, approve: false, reason, operation, ct);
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
            AllOrNone = false,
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

            if (decoded.KeyValues is not [{ ValueKind: JsonValueKind.Number } ticks])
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

    private async Task<Result<CommandAccepted>> RequestOneAsync(CommandRequest request, DeviceId target, DateTimeOffset now, CancellationToken ct)
    {
        var path = request.Path.Value;

        // Step 1: an idempotent repeat returns the existing command and writes nothing; the key with another content is refused.
        var key = request.ClientCommandId;
        var content = key is null ? null : Groups.GroupClientKeys.ContentOf(request);
        if (key is not null)
        {
            var existing = Duplicate(request.Issuer.Identity, key, content!, now);
            if (existing is null && !directory.Keys.IsComplete)
            {
                if (await KeysReadAsync(ct).ConfigureAwait(false) is { } unread)
                {
                    metrics.Request(path, "rejected");
                    return unread;
                }

                now = time.UtcNowMs();
                existing = Duplicate(request.Issuer.Identity, key, content!, now);
            }

            if (existing is { } known)
            {
                metrics.Request(path, known.IsSuccess ? "duplicate" : "rejected");
                return known;
            }
        }

        var (verb, item, refusal) = Prepare(request, target, null, now);
        if (!(await SendAsync(target, verb, item, null, ct).ConfigureAwait(false)).TryGetValue(out var done, out var error))
        {
            metrics.Request(path, "rejected");
            return error;
        }

        if (done.Holder is { } holder)
        {
            // Asked for at the same moment, here or on another node.
            metrics.Request(path, "duplicate");
            if (done.HolderContent is { } first && first != content)
            {
                return CommandErrors.KeyReused();
            }

            Accept(done.Known);
            return new CommandAccepted(holder, false, done.State, 1);
        }

        metrics.Request(path, refusal is null ? "accepted" : "rejected");
        if (refusal is not null)
        {
            return refusal;
        }

        var command = item.Command!;
        Accept(done.Known ?? command with { State = done.State, QueuedAt = done.State == CommandState.Queued ? command.RequestedAt : null });
        return new CommandAccepted(item.Id, false, done.State, 1);
    }

    /// <summary>Waits until this node knows the client keys of earlier commands (CMD §8.2).</summary>
    /// <returns>The refusal when that takes too long: nothing was done.</returns>
    private async Task<Error?> KeysReadAsync(CancellationToken ct)
    {
        try
        {
            await directory.Keys.Complete.WaitAsync(KeysWithin, time, ct).ConfigureAwait(false);
            return null;
        }
        catch (TimeoutException)
        {
            return PipelineErrors.OperationNotYet();
        }
    }

    /// <summary>Whoever got the id can ask for the command, also when this node has not read its records yet (CMD §8.1).</summary>
    private void Accept(Command? command)
    {
        if (command is not null)
        {
            directory.Accept(command, time.GetUtcNow());
        }
    }

    /// <summary>Checks a request for one device; what its partition is asked for, and the refusal if there is one.</summary>
    private (CommandOperationVerb Verb, CommandOperationItem Item, Error? Refusal) Prepare(CommandRequest request, DeviceId target, GroupDecision? group, DateTimeOffset now)
    {
        var id = CommandId.New();
        var validation = validator.Validate(request, id, target, now, group);
        if (validation.Command is { } command)
        {
            return (CommandOperationVerb.Request, new CommandOperationItem(id) { Command = command }, null);
        }

        // The refused request keeps its id for traceability (CMD §11): it is in the error's arguments.
        return (
            CommandOperationVerb.Refuse,
            new CommandOperationItem(id)
            {
                Refusal = new CommandRejectedBody(id, CommandRecordCodec.ToRecord(validation.Error!), request.Path, request.Issuer, request.Reason, group?.GroupId),
                Target = target,
                Correlation = request.Correlation,
                At = now,
            },
            validation.Error!.WithArg("commandId", id.Value));
    }

    private async Task<Result<CommandOperationResult>> SendAsync(DeviceId target, CommandOperationVerb verb, CommandOperationItem item, Guid? operation, CancellationToken ct)
    {
        try
        {
            return (await SendAsync(Partitioning.Of(target), operation ?? Guid.NewGuid(), new CommandOperation(verb, [item]), ct).ConfigureAwait(false))[0];
        }
        catch (PipelineException ex) when (CommandWaiters.IsUnanswered(ex))
        {
            return ex.Error;
        }
    }

    /// <summary>Has the owner of the partition do it (PIP §8.3), and waits until this node shows it.</summary>
    private async Task<IReadOnlyList<CommandOperationResult>> SendAsync(int partition, Guid operation, CommandOperation asked, CancellationToken ct)
    {
        // Registered before anything can be written, so that the records cannot be missed.
        var last = asked.Items.Select(i => CommandOperationHandler.LastRecord(operation, asked.Verb, i.Id)).ToArray();
        var applied = Array.ConvertAll(last, waiters.Register);
        try
        {
            var result = await operations.InvokeAsync(
                partition, CommandOperationHandler.OperationName, operation, JsonSerializer.SerializeToUtf8Bytes(asked, CommandRecordCodec.Info<CommandOperation>()), ct).ConfigureAwait(false);
            var outcome = JsonSerializer.Deserialize(result.Body.Span, CommandRecordCodec.Info<CommandOperationOutcome>())!.Items;
            var shown = Task.WhenAll(applied.Where((_, i) => outcome[i].Recorded));
            if (result.Here)
            {
                await shown.WaitAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await Task.WhenAny(shown, Task.Delay(ShownWithin, time, ct)).ConfigureAwait(false);
            }

            return outcome;
        }
        finally
        {
            Array.ForEach(last, waiters.Forget);
        }
    }

    private static Result ToResult(CommandOperationResult done) => done.Error is { } error ? Result.Failure(error.ToError()) : Result.Success();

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

            if (entry is null && await KeysReadAsync(ct).ConfigureAwait(false) is { } unread)
            {
                metrics.Request(path, "rejected");
                return unread;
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
        var groupId = CommandId.New();
        var (refusal, risk, arguments, approval) = DecideGroup(request, distinct, now, repeat: false);
        refusal ??= request.AllOrNone ? FirstRefusal(request, distinct, new GroupDecision(groupId), now) : null;
        if (refusal is not null)
        {
            audit.GroupRefused(request, distinct, refusal.Code.Value, now);
            metrics.Request(path, "rejected");
            return refusal;
        }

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
            content is null ? null : request.ClientCommandId, content, risk, arguments, validator.ExpiresAt(request, now, approval)), content is null ? ct : CancellationToken.None).ConfigureAwait(false);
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

    /// <summary>Why one of the devices may not get the command, with that device; <see langword="null"/>: all may.</summary>
    private Error? FirstRefusal(CommandRequest request, List<DeviceId> targets, GroupDecision group, DateTimeOffset now) => targets
        .Select(t => validator.Validate(request with { ClientCommandId = null }, CommandId.New(), t, now, group).Error?.WithArg("deviceId", t.Value)).FirstOrDefault(e => e is not null);

    /// <summary>
    /// What a group decides once for all its children: reason and step-up, on a risk one level above its highest child's (CMD §10).
    /// A <paramref name="repeat"/> creates no child that could be refused on its own: it is refused when no target is allowed any more.
    /// </summary>
    /// <returns>The refusal, or <see langword="null"/>; the risk of the group and its arguments, when a target was known; whether a child waits for an approval.</returns>
    private (Error? Refusal, Risk? Risk, IReadOnlyDictionary<string, WpValue>? Arguments, bool Approval) DecideGroup(CommandRequest request, List<DeviceId> distinct, DateTimeOffset now, bool repeat)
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
                        ApprovalRequired = constraints.ApprovalRequired || decision.Constraints.ApprovalRequired,
                    };
                }
            }
        }

        if (repeat && !allowed && denial is not null)
        {
            return (denial, null, read, false);
        }

        var groupRisk = highest == Risk.Normal ? Risk.Sensitive : Risk.Critical;
        if (CommandValidator.CheckReason(request.Reason, groupRisk == Risk.Critical || constraints.ReasonRequired) is { } reasonError)
        {
            return (reasonError, groupRisk, read, false);
        }

        if (request.Issuer is CommandIssuer.User user && validator.RequiresStepUp(groupRisk, constraints)
            && stepUp.Consume(request.StepUpToken, user.SessionId, now) is { IsSuccess: false } stepUpFailure)
        {
            return (stepUpFailure.Error, groupRisk, read, false);
        }

        return (null, read is null ? null : groupRisk, read, constraints.ApprovalRequired);
    }

    /// <summary>
    /// One child per device of a recorded group: the children of a partition together, the partitions side by side. A partition without an
    /// owner does not hold the answer longer than one operation takes; its children follow as soon as it has one (CMD §10).
    /// </summary>
    private async Task<Result<CommandAccepted>> RequestChildrenAsync(CommandId groupId, CommandRequest request, IReadOnlyList<DeviceId> distinct, DateTimeOffset now)
    {
        // From here on the group stands and a repeat returns it: a client that goes away no longer stops its commands half way.
        var decided = new GroupDecision(groupId);
        var child = request with { ClientCommandId = null };
        var prepared = distinct.Select(d => (Target: d, Asked: Prepare(child, d, decided, now))).ToList();
        if (groups.Find(groupId) is { } group)
        {
            audit.GroupRequested(group);
        }

        foreach (var refused in prepared.Where(p => p.Asked.Refusal is not null).GroupBy(p => p.Asked.Refusal!.Code.Value, p => p.Target))
        {
            audit.ChildrenRefused(groupId, request, [.. refused], refused.Key, now);
        }

        var sent = await Task.WhenAll(Operations(request, prepared).Select(p => RequestPartitionAsync(groupId, p.Partition, p.Asked))).ConfigureAwait(false);

        var states = sent.SelectMany(s => s).ToList();
        var result = new CommandAccepted(groupId, true, Overall(states, distinct.Count), distinct.Count);
        _groups[groupId] = result;
        return result;
    }

    /// <summary>
    /// The commands of a group that the node which took the request did not ask for any more (CMD §10). Their time is over: they are recorded
    /// like the others and expire, and none is sent. What cannot be recorded now is found again later.
    /// </summary>
    internal async Task RequestMissingAsync(Groups.GroupRequest group, IReadOnlyList<DeviceId> targets)
    {
        var child = group.Request with { ClientCommandId = null, NotBefore = null };
        var decided = new GroupDecision(group.Id);
        var prepared = targets.Select(d => (Target: d, Asked: Prepare(child, d, decided, group.RequestedAt))).Select(p => p.Asked.Item.Command is { } c && c.ExpiresAt > group.ExpiresAt
            ? p with { Asked = p.Asked with { Item = p.Asked.Item with { Command = c with { ExpiresAt = group.ExpiresAt.Value } } } } // whatever this node's options say
            : p).ToList();
        await Task.WhenAll(Operations(child, prepared).Select(async p =>
        {
            foreach (var (id, asked) in p.Asked)
            {
                if (!await TryRequestChildrenAsync(p.Partition, id, asked).ConfigureAwait(false))
                {
                    return;
                }
            }
        })).ConfigureAwait(false);
    }

    /// <summary>What each partition is asked for: at most 100 children and about 512 KB at once.</summary>
    private static IEnumerable<(int Partition, IReadOnlyList<(Guid Id, CommandOperation Asked)> Asked)> Operations(
        CommandRequest request, IEnumerable<(DeviceId Target, (CommandOperationVerb Verb, CommandOperationItem Item, Error? Refusal) Asked)> prepared)
    {
        var perOperation = Math.Clamp(MaxOperationBytes / (BytesPerChild + ArgumentBytes(request)), 1, MaxChildrenPerOperation);
        return prepared.GroupBy(p => Partitioning.Of(p.Target), p => p.Asked).Select(devices => (devices.Key, (IReadOnlyList<(Guid, CommandOperation)>)
        [
            .. devices
                .GroupBy(c => c.Verb, c => c.Item)
                .SelectMany(v => v.Chunk(perOperation).Select(items => (Guid.NewGuid(), new CommandOperation(v.Key, items)))),
        ]));
    }

    /// <summary>The state a group is answered with: what its first accepted children are in.</summary>
    private static CommandState Overall(List<CommandState> states, int expected) =>
        states.Contains(CommandState.Queued) ? CommandState.Queued
            : states.FirstOrDefault(s => s != CommandState.Rejected, states.Count < expected ? CommandState.Requested : CommandState.Rejected);

    private static int ArgumentBytes(CommandRequest request) =>
        request.Arguments.ValueKind == JsonValueKind.Undefined ? 0 : request.Arguments.GetRawText().Length;

    private async Task<IReadOnlyList<CommandState>> RequestPartitionAsync(CommandId group, int partition, IReadOnlyList<(Guid Id, CommandOperation Asked)> asked)
    {
        var states = new List<CommandState>();
        for (var i = 0; i < asked.Count; i++)
        {
            try
            {
                states.AddRange(await RequestChildrenAsync(partition, asked[i].Id, asked[i].Asked).ConfigureAwait(false));
            }
            catch (PipelineException ex) when (CommandWaiters.IsUnanswered(ex))
            {
                // The same operations again until each is answered: a child whose time is over by then expires like any that waited.
                var rest = asked.Skip(i).ToList();
                groups.InBackground(group, async stop =>
                {
                    foreach (var (id, operation) in rest)
                    {
                        while (!await TryRequestChildrenAsync(partition, id, operation).ConfigureAwait(false))
                        {
                            await Task.Delay(_repeatChildren, time, stop).ConfigureAwait(false);
                        }
                    }
                });
                break;
            }
        }

        return states;
    }

    private async Task<bool> TryRequestChildrenAsync(int partition, Guid id, CommandOperation asked)
    {
        try
        {
            await RequestChildrenAsync(partition, id, asked).ConfigureAwait(false);
            return true;
        }
        catch (PipelineException ex) when (CommandWaiters.IsUnanswered(ex))
        {
            return false;
        }
    }

    private async Task<IEnumerable<CommandState>> RequestChildrenAsync(int partition, Guid id, CommandOperation asked)
    {
        var done = await SendAsync(partition, id, asked, CancellationToken.None).ConfigureAwait(false);
        foreach (var item in asked.Items)
        {
            metrics.Request((item.Command?.Path ?? item.Refusal!.Path!.Value).Value, asked.Verb == CommandOperationVerb.Request ? "accepted" : "rejected");
        }

        return done.Select(d => d.State);
    }

    private async Task<Result> DecideAsync(CommandId id, UserId approver, bool approve, string? reason, Guid? operation, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (directory.Find(id, now) is not { } known)
        {
            return CommandErrors.CommandNotFound(id);
        }

        // The rights are looked at here; the partition looks at the state first and then uses the answer.
        var lost = approve ? rights.RefusalOf(known) : null;
        var item = new CommandOperationItem(id)
        {
            By = approver,
            Reason = reason,
            Known = known.State,
            Denied = authorizer.CanApprove(approver, known, now) ? null : OperationError.From(CommonErrors.Forbidden(PermissionCode.FromTrusted("commands.approve"))),
            Lost = lost is null ? null : OperationError.From(lost),
        };
        if (!(await SendAsync(known.Target, approve ? CommandOperationVerb.Approve : CommandOperationVerb.Reject, item, operation, ct).ConfigureAwait(false))
            .TryGetValue(out var done, out var error))
        {
            return error;
        }

        return ToResult(done);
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
