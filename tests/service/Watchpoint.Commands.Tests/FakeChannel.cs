using System.Collections.Concurrent;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Commands.Tests;

/// <summary>
/// The connector channel of the dispatch tests: every call is recorded and waits until the test completes it
/// (<see cref="Complete"/>), unless <see cref="Handler"/> answers it. Cancellation at the deadline is honoured unless
/// <see cref="IgnoreCancellation"/> is set (a connector that never returns).
/// </summary>
internal sealed class FakeChannel : IConnectionCommandChannel
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<ConnectorCommandResult>> _pending = new();
    private readonly List<ConnectorCommand> _calls = [];
    private readonly List<IReadOnlyList<ConnectorCommand>> _batches = [];
    private readonly List<ulong?> _fences = [];
    private int _inFlight;

    /// <summary>Answers calls directly instead of waiting for <see cref="Complete"/>.</summary>
    public Func<ConnectorCommand, ConnectorCommandResult>? Handler { get; set; }

    /// <summary>Whether a waiting call ignores its cancellation token.</summary>
    public bool IgnoreCancellation { get; set; }

    /// <summary>The most calls in flight at the same time.</summary>
    public int MaxInFlight { get; private set; }

    public IReadOnlyList<ConnectorCommand> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>The fencing tokens the dispatch passed, one per call or batch, in order (spec CLU §5).</summary>
    public IReadOnlyList<ulong?> Fences
    {
        get
        {
            lock (_fences)
            {
                return [.. _fences];
            }
        }
    }

    public ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectionId connection, ConnectorCommand command, ulong? fencingToken, CancellationToken ct)
    {
        lock (_fences)
        {
            _fences.Add(fencingToken);
        }

        return ExecuteAsync(connection, command, ct);
    }

    public ValueTask<IReadOnlyList<ConnectorCommandResult>> ExecuteBatchAsync(
        ConnectionId connection, IReadOnlyList<ConnectorCommand> commands, ulong? fencingToken, CancellationToken ct)
    {
        lock (_fences)
        {
            _fences.Add(fencingToken);
        }

        return ExecuteBatchAsync(connection, commands, ct);
    }

    /// <summary>Who moved a camera, in order.</summary>
    public ConcurrentQueue<PtzCaller> Movers { get; } = new();

    /// <summary>Somebody else has the camera.</summary>
    public Error? CameraRefusal { get; set; }

    public async Task<Result<ConnectorCommandResult>> MoveCameraAsync(ConnectionId connection, ConnectorCommand command, ulong? fencingToken, PtzCaller caller, CancellationToken ct)
    {
        Movers.Enqueue(caller);
        return CameraRefusal is { } no ? no : await ExecuteAsync(connection, command, fencingToken, ct).ConfigureAwait(false);
    }

    /// <summary>The calls waiting for <see cref="Complete"/>.</summary>
    public int Waiting => _pending.Count;

    public async ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectionId connection, ConnectorCommand command, CancellationToken ct)
    {
        // The waiter exists before the call is visible in Calls, so a test that saw the call can complete it.
        var handler = Handler;
        var waiter = handler is null
            ? _pending.GetOrAdd(command.CommandId, _ => new TaskCompletionSource<ConnectorCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously))
            : null;
        lock (_calls)
        {
            _calls.Add(command);
            MaxInFlight = Math.Max(MaxInFlight, ++_inFlight);
        }

        try
        {
            if (waiter is null)
            {
                return handler!(command);
            }

            return IgnoreCancellation ? await waiter.Task.ConfigureAwait(false) : await waiter.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_calls)
            {
                _inFlight--;
            }
        }
    }

    /// <summary>Whether the connector executes batches.</summary>
    public bool Batches { get; set; }

    /// <summary>The batches executed, in order.</summary>
    public IReadOnlyList<IReadOnlyList<ConnectorCommand>> BatchCalls
    {
        get
        {
            lock (_batches)
            {
                return [.. _batches];
            }
        }
    }

    /// <summary>Answers each command of a batch (default: success).</summary>
    public Func<ConnectorCommand, ConnectorCommandResult> BatchHandler { get; set; } = _ => ConnectorCommandResult.Succeeded();

    public ValueTask<IReadOnlyList<ConnectorCommandResult>> ExecuteBatchAsync(ConnectionId connection, IReadOnlyList<ConnectorCommand> commands, CancellationToken ct)
    {
        lock (_batches)
        {
            _batches.Add(commands);
        }

        return ValueTask.FromResult<IReadOnlyList<ConnectorCommandResult>>([.. commands.Select(BatchHandler)]);
    }

    public bool SupportsBatch(ConnectionId connection) => Batches;

    /// <summary>Completes the waiting call of a command.</summary>
    public void Complete(Guid commandId, ConnectorCommandResult result)
    {
        if (!_pending.TryRemove(commandId, out var waiter))
        {
            throw new InvalidOperationException($"No waiting call for {commandId}.");
        }

        waiter.TrySetResult(result);
    }

    /// <summary>Completes every waiting call (end of a test).</summary>
    public void ReleaseAll()
    {
        foreach (var id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out var waiter))
            {
                waiter.TrySetResult(ConnectorCommandResult.Succeeded());
            }
        }
    }
}
