using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Pipeline.Internal.Log;

/// <inheritdoc cref="IEventLogWriteStatus"/>
internal sealed class LogWriteStatus(TimeProvider time) : IEventLogWriteStatus
{
    /// <summary>One outage is one record: it ends when nothing was refused for this long. Longer than an append waits, so that it does not end between two.</summary>
    internal static readonly TimeSpan Quiet = TimeSpan.FromSeconds(60);

    /// <summary>
    /// A stream that took nothing for this long, although something was tried all the time, does not write. An election of a leader takes up to 9 s, a restart
    /// of the server about 1 s (spec PIP §7.3).
    /// </summary>
    internal static readonly TimeSpan Silent = TimeSpan.FromSeconds(15);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTimeOffset Since, bool Refused)> _waiting = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _took = new(StringComparer.Ordinal);
    private UnrecordedObservations? _open;
    private UnrecordedObservations? _closed;

    public IReadOnlyList<StreamRefusal> Refused
    {
        get
        {
            lock (_gate)
            {
                var now = time.GetUtcNow();
                return [.. _waiting.Where(r => r.Value.Refused || now - r.Value.Since >= Silent).Select(r => new StreamRefusal(r.Key, r.Value.Since)).OrderBy(r => r.Stream, StringComparer.Ordinal)];
            }
        }
    }

    public UnrecordedObservations? Unrecorded
    {
        get
        {
            lock (_gate)
            {
                return (_closed, _open) switch
                {
                    ({ } closed, { } open) => closed with { Count = closed.Count + open.Count, To = open.To },
                    var (closed, open) => closed ?? open,
                };
            }
        }
    }

    public UnrecordedObservations? ToTell()
    {
        lock (_gate)
        {
            if (_closed is null && _open is { } open && time.GetUtcNow() - open.To >= Quiet)
            {
                (_closed, _open) = (open, null);
            }

            return _closed;
        }
    }

    public void Told(Guid id)
    {
        lock (_gate)
        {
            if (_closed?.Id == id)
            {
                _closed = null;
            }
        }
    }

    /// <summary>A report was refused because the log does not write.</summary>
    public void NotRecorded()
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            _open = _open is { } open ? open with { Count = open.Count + 1, To = now } : new UnrecordedObservations(Guid.CreateVersion7(), 1, now, now);
        }
    }

    /// <summary>A record is on its way to the stream. Until one is taken nobody knows whether it writes.</summary>
    /// <param name="stream">The stream name.</param>
    public void Tries(string stream)
    {
        lock (_gate)
        {
            _waiting.TryAdd(stream, (time.GetUtcNow(), false));
        }
    }

    /// <summary>The stream took records.</summary>
    /// <param name="stream">The stream name.</param>
    public void Takes(string stream)
    {
        lock (_gate)
        {
            _waiting.Remove(stream);
            _took[stream] = time.GetUtcNow();
        }
    }

    /// <summary>The stream took no record in the time an append has.</summary>
    /// <param name="stream">The stream name.</param>
    public void Refuses(string stream)
    {
        lock (_gate)
        {
            _waiting[stream] = (_waiting.TryGetValue(stream, out var before) ? before.Since : time.GetUtcNow(), true);
        }
    }

    /// <summary>The stream has records of another node. That says nothing about what this node waits for, only that the stream is in use.</summary>
    /// <param name="stream">The stream name.</param>
    public void Grows(string stream)
    {
        lock (_gate)
        {
            _took[stream] = time.GetUtcNow();
        }
    }

    /// <summary>How long the stream has taken nothing.</summary>
    /// <param name="stream">The stream name.</param>
    /// <returns>The time; the longest there is when it was never seen to take anything.</returns>
    public TimeSpan QuietFor(string stream)
    {
        lock (_gate)
        {
            return _took.TryGetValue(stream, out var took) ? time.GetUtcNow() - took : TimeSpan.MaxValue;
        }
    }

    /// <summary>Gets the streams that have not taken what was sent to them.</summary>
    public IReadOnlyList<string> Waiting
    {
        get
        {
            lock (_gate)
            {
                return [.. _waiting.Keys];
            }
        }
    }
}
