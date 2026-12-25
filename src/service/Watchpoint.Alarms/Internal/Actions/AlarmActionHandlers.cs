using Watchpoint.Alarms.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Actions;

/// <summary>
/// <c>Command</c> actions (spec ALM §14): a CMD request with issuer <see cref="CommandIssuer.AlarmAction"/> under the action identity, correlated
/// with the alarm. The outcome is the request's: accepted (the command itself is tracked by CMD) or refused.
/// </summary>
/// <param name="identity">The action identity.</param>
/// <param name="resolve">Resolves the command service when first needed (not at construction: CMD depends on the pipeline, whose
/// subscribers include the alarm runtime); <see langword="null"/> (no CMD module) makes the kind unavailable.</param>
internal sealed class CommandActionHandler(IAlarmActionIdentity identity, Func<ICommandService?> resolve) : IAlarmActionHandler
{
    private readonly Lazy<ICommandService?> _commands = new(resolve);

    /// <summary>Initializes a new instance of the <see cref="CommandActionHandler"/> class with a command service at hand.</summary>
    /// <param name="identity">The action identity.</param>
    /// <param name="commands">The command service; <see langword="null"/> makes the kind unavailable.</param>
    public CommandActionHandler(IAlarmActionIdentity identity, ICommandService? commands = null)
        : this(identity, () => commands)
    {
    }

    /// <inheritdoc />
    public AlarmActionKind Kind => AlarmActionKind.Command;

    /// <inheritdoc />
    public bool Available => identity.Available && _commands.Value is not null;

    /// <inheritdoc />
    public async Task<Result> ExecuteAsync(AlarmActionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var invalid = AlarmActionParameters.ParseCommand(request.Action.Parameters, out var parameters);
        if (invalid is not null || parameters is null)
        {
            return Invalid(invalid);
        }

        CommandTargetSpec target;
        switch (parameters.Target)
        {
            case CommandActionTarget.Source when request.Alarm.Source.Device is { } source:
                target = new CommandTargetSpec.Device(source);
                break;
            case CommandActionTarget.Source:
                return Error.Conflict(AlarmErrors.ActionNoSource, ("alarm", request.Alarm.Id.ToString()));
            case CommandActionTarget.Device device:
                target = new CommandTargetSpec.Device(device.Id);
                break;
            case CommandActionTarget.Selector selector:
                target = new CommandTargetSpec.Selector(selector.Query);
                break;
            default:
                return Error.Conflict(AlarmErrors.RuleActionInvalid);
        }

        var issuer = new CommandIssuer.AlarmAction(request.Alarm.Id, request.Rule.Id, await identity.GetAsync(ct).ConfigureAwait(false));
        var result = await _commands.Value!.RequestAsync(new CommandRequest(target, parameters.Command, parameters.Arguments, issuer, "alarm " + request.Rule.Key,
            StepUpToken: null, ClientCommandId: null, Priority: null, NotBefore: null, Timeout: null, new RecordCorrelation(Alarm: request.Alarm.Id)), ct).ConfigureAwait(false);
        return result.IsSuccess ? Result.Success() : Result.Failure(result.Error);
    }

    /// <summary>The error of action parameters that do not match the kind (rules compile only with valid ones, so a stored rule changed elsewhere).</summary>
    /// <param name="pointer">The pointer of the parameter, relative to <c>parameters</c>.</param>
    /// <returns>The error.</returns>
    internal static Error Invalid(string? pointer) =>
        Error.Validation(AlarmErrors.RuleActionInvalid, [FieldError.Create("/parameters" + pointer, ErrorCode.FromTrusted(AlarmErrors.RuleActionInvalid))]);
}

/// <summary><c>Notify</c> actions (spec ALM §14): the notification hook, with the action's parameters (channels, recipients, template) for NOT (M5).</summary>
/// <param name="hook">The hook.</param>
internal sealed class NotifyActionHandler(IAlarmNotificationHook hook) : IAlarmActionHandler
{
    /// <inheritdoc />
    public AlarmActionKind Kind => AlarmActionKind.Notify;

    /// <inheritdoc />
    public Task<Result> ExecuteAsync(AlarmActionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        hook.Notify(new AlarmNotification(request.Alarm, "action", [], Parameters: request.Action.Parameters, On: request.Action.On, At: request.At));
        return Task.FromResult(Result.Success());
    }
}

/// <summary>A popup an action asks for: the live topic shows it to the sessions that see the alarm.</summary>
/// <param name="Alarm">The alarm.</param>
/// <param name="Audience">The user groups and workstations (none: everyone who sees the alarm).</param>
internal sealed record AlarmPopup(Alarm Alarm, PopupActionParameters Audience);

/// <summary>Carries the popups of <c>Popup</c> actions to the live topic (which depends on the runtime, so the handler cannot depend on it).</summary>
internal sealed class AlarmPopupChannel
{
    /// <summary>Raised for every popup; the handler returns the number of sessions it was sent to.</summary>
    public event Func<AlarmPopup, Task<int>>? Requested;

    /// <summary>Sends a popup.</summary>
    /// <param name="popup">The popup.</param>
    /// <returns>The number of sessions it was sent to.</returns>
    public Task<int> SendAsync(AlarmPopup popup) => Requested?.Invoke(popup) ?? Task.FromResult(0);
}

/// <summary><c>Popup</c> actions (spec ALM §14): a live <c>Notice</c> <c>alarm.popup</c> to the sessions that see the alarm, limited to the user groups given.</summary>
/// <param name="channel">The popup channel.</param>
internal sealed class PopupActionHandler(AlarmPopupChannel channel) : IAlarmActionHandler
{
    /// <inheritdoc />
    public AlarmActionKind Kind => AlarmActionKind.Popup;

    /// <inheritdoc />
    public async Task<Result> ExecuteAsync(AlarmActionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var invalid = AlarmActionParameters.ParsePopup(request.Action.Parameters, out var audience);
        if (invalid is not null || audience is null)
        {
            return Result.Failure(CommandActionHandler.Invalid(invalid));
        }

        await channel.SendAsync(new AlarmPopup(request.Alarm, audience)).ConfigureAwait(false);
        return Result.Success();
    }
}
