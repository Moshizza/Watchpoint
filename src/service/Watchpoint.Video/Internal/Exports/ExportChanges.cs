using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Storage;

namespace Watchpoint.Video.Internal.Exports;

/// <summary>Which exports changed, for the people connected to this node: another node may have made the change, so what is in the database is compared.</summary>
internal sealed class ExportChanges : IDisposable
{
    private readonly SemaphoreSlim _asked = new(0, 1);
    private Dictionary<Guid, (CameraExportState State, int Progress)> _seen = [];

    /// <summary>An export was added, went on, or ended.</summary>
    public event Action<Guid>? Changed;

    public void Dispose() => _asked.Dispose();

    /// <summary>Somebody on this node asked for something: the worker looks at once.</summary>
    public void Wake()
    {
        lock (_asked)
        {
            if (_asked.CurrentCount == 0)
            {
                _asked.Release();
            }
        }
    }

    public Task WaitAsync(CancellationToken ct) => _asked.WaitAsync(ct);

    /// <summary>Compares with the round before.</summary>
    /// <param name="open">The exports that did not end.</param>
    public void See(IEnumerable<ExportRecord> open)
    {
        var now = open.Where(e => e.FinishedAt is null).ToDictionary(e => e.Id, e => (e.State, e.Progress));
        var before = _seen;
        _seen = now;
        foreach (var id in now.Where(e => !before.TryGetValue(e.Key, out var was) || was != e.Value).Select(e => e.Key).Concat(before.Keys.Where(id => !now.ContainsKey(id))))
        {
            Changed?.Invoke(id);
        }
    }
}
