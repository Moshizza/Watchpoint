using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.HostProtocol;

namespace Watchpoint.Integrations.Hosting.Internal.Remote;

/// <summary>
/// Ending instances that do not end by themselves (IHO §9, T4.01g). The host says what it can do; the node decides: it allows a
/// host restart once per connection until its settings change (or the node restarts), and once an hour per host. An end that
/// got no answer is kept and asked again when the host is back, before anything is initialized there; another process of the
/// host (its start id) says that everything the earlier one ran is gone.
/// </summary>
internal sealed partial class RemoteHost
{
    /// <summary>The least time between two restarts the node allows one host.</summary>
    public static readonly TimeSpan RestartInterval = TimeSpan.FromHours(1);

    private readonly Dictionary<string, PendingEnd> _ends = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, string> _restartedFor = [];
    private readonly HashSet<Guid> _goneAfterAll = [];
    private DateTimeOffset? _lastRestart;
    private string? _processStartId;
    private bool _endsInstances;
    private bool _restarting;

    public bool EndsInstances
    {
        get
        {
            lock (_lock)
            {
                return _endsInstances;
            }
        }
    }

    public async Task<bool> AbandonAsync(RemoteConnector instance, NodeHostSession? session)
    {
        ArgumentNullException.ThrowIfNull(instance);
        Detach(instance);
        if (session is null)
        {
            return true;
        }

        PendingEnd? end = null;
        NodeHostSession? current = null;
        lock (_lock)
        {
            if (_endsInstances)
            {
                _orphans.Remove(instance.InstanceId);
                end = Pending(instance.InstanceId, instance);
                current = _state == HostState.Ready ? _session : null;
            }
        }

        var gone = false;
        if (end is not null)
        {
            if (current is not null)
            {
                _ = AskAsync(end, current);
            }

            try
            {
                gone = await end.Done.Task.WaitAsync(env.Options.EndInstanceWait, Time).ConfigureAwait(false);
            }
            catch (TimeoutException) when (!end.Done.Task.IsCompleted)
            {
                lock (_lock)
                {
                    end.GivenUp = true;
                }
            }
        }

        if (!gone)
        {
            HostingLog.OldInstanceMayRun(env.Logger, instance.Spec.ConnectionId, Id);
        }

        return gone;
    }

    public async Task<bool> SettleAsync(RemoteConnector instance, NodeHostSession session)
    {
        ArgumentNullException.ThrowIfNull(instance);
        await AskPendingAsync(session).ConfigureAwait(false);
        lock (_lock)
        {
            return _restarting ? throw Unavailable() : _goneAfterAll.Remove(instance.Spec.ConnectionId);
        }
    }

    public async Task<bool> EndPredecessorAsync(RemoteConnector instance, string predecessorId, NodeHostSession session)
    {
        ArgumentNullException.ThrowIfNull(instance);
        PendingEnd end;
        lock (_lock)
        {
            end = Pending(predecessorId, instance);
        }

        await AskAsync(end, session).ConfigureAwait(false);

        // No answer (the link dropped) or a restart: the start fails and is tried again.
        return end.Done.Task.IsCompletedSuccessfully ? await end.Done.Task.ConfigureAwait(false) : throw Unavailable();
    }

    /// <summary>The end owed for an instance (locked).</summary>
    private PendingEnd Pending(string instanceId, RemoteConnector successorOrSelf)
    {
        if (!_ends.TryGetValue(instanceId, out var end))
        {
            _ends[instanceId] = end = new PendingEnd(instanceId, successorOrSelf.Spec.ConnectionId, successorOrSelf.SettingsJson);
        }

        return end;
    }

    /// <summary>Another process of the host answers: all the earlier one ran is gone (locked).</summary>
    private void NoteProcess(Hello hello)
    {
        _endsInstances = hello.EndsInstances;
        if (_processStartId is { } before && !string.Equals(before, hello.ProcessStartId, StringComparison.Ordinal))
        {
            foreach (var end in _ends.Values.ToList())
            {
                // A restart was allowed and the answer never came: the new process says it happened.
                if (end.Reserved)
                {
                    end.Reserved = false;
                    CountRestart(end);
                }

                Resolve(end, gone: true);
            }

            _restarting = false;
        }

        _processStartId = hello.ProcessStartId;
    }

    private void Resolve(PendingEnd end, bool gone)
    {
        _ends.Remove(end.InstanceId);
        if (gone && end.GivenUp)
        {
            _goneAfterAll.Add(end.ConnectionId);
        }

        end.Done.TrySetResult(gone);
    }

    private Task AskPendingAsync(NodeHostSession session)
    {
        PendingEnd[] ends;
        lock (_lock)
        {
            ends = [.. _ends.Values];
        }

        return Task.WhenAll(ends.Select(e => AskAsync(e, session)));
    }

    /// <summary>Asks the host for one end; asking again while the answer is out waits for that one.</summary>
    private Task AskAsync(PendingEnd end, NodeHostSession session)
    {
        lock (_lock)
        {
            if (end.Done.Task.IsCompleted)
            {
                return Task.CompletedTask;
            }

            if (end.Asking is not { IsCompleted: false } || !ReferenceEquals(end.AskedOn, session))
            {
                end.AskedOn = session;
                end.Asking = AskCoreAsync(end, session);
            }

            return end.Asking;
        }
    }

    private async Task AskCoreAsync(PendingEnd end, NodeHostSession session)
    {
        // Nothing leaves on a link that is down: no restart is reserved for it.
        if (session.HasEnded || !session.IsAttached)
        {
            return;
        }

        bool allow;
        lock (_lock)
        {
            var now = Time.GetUtcNow();
            allow = end.Reserved
                || (!(_restartedFor.TryGetValue(end.ConnectionId, out var settings) && string.Equals(settings, end.Settings, StringComparison.Ordinal))
                    && (_lastRestart is not { } last || now - last >= RestartInterval));
            if (allow && !end.Reserved)
            {
                // Reserved until an answer says otherwise: two bad connections do not restart the host in turn, and a lost
                // answer does not let one of them do it again.
                (end.Reserved, end.Previous, _lastRestart) = (true, _lastRestart, now);
            }
        }

        if (allow)
        {
            // Said before the host is asked: what its other instances report while it stops may come before its answer.
            ExpectRestart(end, env.Options.EndInstanceWait);
        }

        var outcome = EndInstanceReply.Types.Outcome.Unspecified;
        var answered = false;
        try
        {
            var reply = await session.RequestAsync(new Request { InstanceId = end.InstanceId, EndInstance = new EndInstance { AllowHostRestart = allow } },
                RequestTimeouts.EndInstance, cancelAt: null, CancellationToken.None).ConfigureAwait(false);
            outcome = reply.Ended?.Outcome ?? outcome;
            answered = true;
        }
        catch (HostLinkException)
        {
            // Kept: asked again when the host is back.
        }

        if (!answered)
        {
            return;
        }

        if (allow && outcome != EndInstanceReply.Types.Outcome.Restarting)
        {
            ExpectRestart(end, TimeSpan.Zero);
        }

        lock (_lock)
        {
            var reserved = end.Reserved;
            end.Reserved = false;
            if (outcome == EndInstanceReply.Types.Outcome.Restarting)
            {
                CountRestart(end);
                return;
            }

            if (reserved)
            {
                _lastRestart = end.Previous;
            }

            // Anything but "gone" leaves it running.
            Resolve(end, outcome == EndInstanceReply.Types.Outcome.Gone);
        }
    }

    /// <summary>Tells the other instances that the host may restart under them, or that it will not.</summary>
    private void ExpectRestart(PendingEnd end, TimeSpan within)
    {
        RemoteConnector[] others;
        lock (_lock)
        {
            others = [.. _instances.Where(i => i.Spec.ConnectionId != end.ConnectionId)];
        }

        foreach (var instance in others)
        {
            instance.OnHostRestartExpected(within);
        }
    }

    /// <summary>The host restarts for an end (locked): counted for its connection, and told with who restarts with it.</summary>
    private void CountRestart(PendingEnd end)
    {
        _restarting = true;
        _restartedFor[end.ConnectionId] = end.Settings;
        var list = string.Join(", ", _instances.Select(i => i.Spec.ConnectionId).Where(c => c != end.ConnectionId).Distinct());
        HostingLog.RestartingForInstance(env.Logger, Id, end.ConnectionId, list);
        Record("restartForAbandoned", $"connection {end.ConnectionId} did not end; restarted with: {(list.Length == 0 ? "no other connection" : list)}");
    }

    private sealed class PendingEnd(string instanceId, Guid connectionId, string settings)
    {
        public string InstanceId { get; } = instanceId;

        public Guid ConnectionId { get; } = connectionId;

        public string Settings { get; } = settings;

        /// <summary>Gets the answer: whether the instance is gone.</summary>
        public TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task? Asking { get; set; }

        public NodeHostSession? AskedOn { get; set; }

        /// <summary>Gets or sets whether a host restart is reserved for this end: asked with it allowed, not answered yet.</summary>
        public bool Reserved { get; set; }

        /// <summary>Gets or sets the last restart before the reservation, restored when the host does not restart.</summary>
        public DateTimeOffset? Previous { get; set; }

        /// <summary>Gets or sets whether the runtime stopped waiting: the successor was told that the old one may run.</summary>
        public bool GivenUp { get; set; }
    }
}
