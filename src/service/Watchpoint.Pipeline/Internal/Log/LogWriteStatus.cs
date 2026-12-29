using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Pipeline.Internal.Log;

/// <inheritdoc cref="IEventLogWriteStatus"/>
internal sealed class LogWriteStatus(TimeProvider time) : IEventLogWriteStatus
{
    /// <summary>One outage is one record: it ends when nothing was refused for this long. Longer than an append waits, so that it does not end between two.</summary>
    internal static readonly TimeSpan Quiet = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan _forgetAfter = TimeSpan.FromMinutes(2);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTimeOffset Since, DateTimeOffset Last)> _refused = new(StringComparer.Ordinal);
    private UnrecordedObservations? _open;
    private UnrecordedObservations? _closed;

    public IReadOnlyList<StreamRefusal> Refused
    {
        get
        {
            lock (_gate)
            {
                var now = time.GetUtcNow();
                return [.. _refused.Where(r => now - r.Value.Last < _forgetAfter).Select(r => new StreamRefusal(r.Key, r.Value.Since)).OrderBy(r => r.Stream, StringComparer.Ordinal)];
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

    /// <summary>The stream took records.</summary>
    /// <param name="stream">The stream name.</param>
    public void Takes(string stream)
    {
        lock (_gate)
        {
            _refused.Remove(stream);
        }
    }

    /// <summary>The stream took no record in the time an append has.</summary>
    /// <param name="stream">The stream name.</param>
    public void Refuses(string stream)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            _refused[stream] = _refused.TryGetValue(stream, out var before) && now - before.Last < _forgetAfter ? before with { Last = now } : (now, now);
        }
    }
}
