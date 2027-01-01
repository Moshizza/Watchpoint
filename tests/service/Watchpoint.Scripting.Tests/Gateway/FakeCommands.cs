using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>The command service as the gateway sees it. What the real one decides is tested there (CMD-U-166…).</summary>
internal sealed class FakeCommands : ICommandService, ICommandOutcomes
{
    private readonly Dictionary<CommandId, Command> _commands = [];
    private readonly Dictionary<CommandId, CommandGroup> _groups = [];
    private event Action? Changed;

    public List<CommandRequest> Requests { get; } = [];

    /// <summary>Answers in the place of the service, by the number of the request.</summary>
    public Func<int, CancellationToken, Task<Result<CommandAccepted>>>? Answer { get; set; }

    public CommandState AcceptedAs { get; set; } = CommandState.Queued;

    /// <summary>Completes with every accepted request.</summary>
    public TaskCompletionSource<CommandAccepted> Accepted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when a call waits for an outcome.</summary>
    public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<Result<CommandAccepted>> RequestAsync(CommandRequest request, CancellationToken ct)
    {
        Requests.Add(request);
        if (Answer is { } answer)
        {
            var given = await answer(Requests.Count, ct);
            if (!given.IsSuccess)
            {
                return given;
            }
        }

        var id = CommandId.New();
        var accepted = new CommandAccepted(id, false, AcceptedAs, 1);
        if (request.Target is CommandTargetSpec.Devices several)
        {
            List<CommandGroupChild> children = [];
            foreach (var device in several.Ids)
            {
                var child = CommandId.New();
                _commands[child] = New(child, device, request);
                children.Add(new CommandGroupChild(device, child, AcceptedAs));
            }

            _groups[id] = new CommandGroup(id, request.Path, request.Issuer, DateTimeOffset.UnixEpoch, new CommandGroupCounters(children.Count, 0, 0, 0, 0, 0, 0, children.Count), children, null, null);
            accepted = new CommandAccepted(id, true, AcceptedAs, children.Count);
        }
        else
        {
            _commands[id] = New(id, ((CommandTargetSpec.Device)request.Target).Id, request);
        }

        Accepted.TrySetResult(accepted);
        return accepted;
    }

    public void Set(CommandId id, Func<Command, Command> change)
    {
        _commands[id] = change(_commands[id]);
        Changed?.Invoke();
    }

    public void SetChild(CommandId group, int index, CommandState state, string? refusal = null)
    {
        var now = _groups[group];
        var child = now.Children[index] with { State = state, Refusal = refusal };
        if (refusal is null)
        {
            _commands[child.CommandId!.Value] = _commands[child.CommandId.Value] with { State = state };
        }

        _groups[group] = now with { Children = [.. now.Children.Select((c, i) => i == index ? child : c)] };
        Changed?.Invoke();
    }

    public Result<Command> Get(CommandId id) => _commands.TryGetValue(id, out var command) ? command : Error.NotFound("commands.not_found");

    public Result<CommandGroup> GetGroup(CommandId id) => _groups.TryGetValue(id, out var group) ? group : Error.NotFound("commands.not_found");

    public Task<Command> UntilAsync(CommandId id, Func<Command, bool> until, CancellationToken ct) => WaitAsync(() => _commands[id], until, ct);

    public Task<CommandGroup> GroupUntilAsync(CommandId id, Func<CommandGroup, bool> until, CancellationToken ct) => WaitAsync(() => _groups[id], until, ct);

    public Task<Result> CancelAsync(CommandId id, CommandIssuer actor, CancellationToken ct, Guid? operation = null) => throw new NotSupportedException();

    public Task<Result> ApproveAsync(CommandId id, UserId approver, SessionId session, CancellationToken ct, Guid? operation = null) => throw new NotSupportedException();

    public Task<Result> RejectAsync(CommandId id, UserId approver, string reason, CancellationToken ct, Guid? operation = null) => throw new NotSupportedException();

    public Result<Page<Command>> List(CommandListQuery query, PageRequest page) => throw new NotSupportedException();

    public IReadOnlyList<AvailableCommand> GetAvailable(DeviceId device, CommandIssuer who) => throw new NotSupportedException();

    public Task<Result<CommandAccepted>> RetryFailedAsync(CommandId id, CommandIssuer issuer, string? reason, string? stepUpToken, CancellationToken ct) => throw new NotSupportedException();

    private async Task<T> WaitAsync<T>(Func<T> read, Func<T, bool> until, CancellationToken ct)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Changed += Look;
        Look();
        Waiting.TrySetResult();
        try
        {
            return await done.Task.WaitAsync(ct);
        }
        finally
        {
            Changed -= Look;
        }

        void Look()
        {
            if (until(read()))
            {
                done.TrySetResult(read());
            }
        }
    }

    private Command New(CommandId id, DeviceId target, CommandRequest request) => new()
    {
        Id = id,
        Target = target,
        Path = request.Path,
        Arguments = new Dictionary<string, WpValue>(),
        Issuer = request.Issuer,
        EffectiveRisk = Risk.Normal,
        Priority = request.Priority ?? Watchpoint.Commands.Contracts.CommandPriority.Normal,
        Timeout = TimeSpan.FromSeconds(5),
        ExpiresAt = DateTimeOffset.MaxValue,
        State = AcceptedAs,
        RequestedAt = DateTimeOffset.UnixEpoch,
        Verification = Verifies ? new ExpectedEffect(PropertyPath.FromTrusted("doorPosition.position"), null, null, TimeSpan.FromSeconds(5)) : null,
    };

    public bool Verifies { get; set; }
}
