using System.Collections.Concurrent;

namespace Watchpoint.Files.Internal.Http;

/// <summary>
/// One audit record per user, file and five minutes (spec FIL §6.1): a video player asks for many ranges. By time only, never
/// by where a range starts, so no way of asking goes unrecorded.
/// </summary>
internal sealed class DownloadAudit(TimeProvider time)
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    private const int PruneAt = 10_000;
    private readonly ConcurrentDictionary<(Guid User, Guid File), DateTimeOffset> _recorded = new();

    /// <summary>Whether to record now; a caller that fails to write calls <see cref="Forget"/>.</summary>
    public bool Due(Guid user, Guid file)
    {
        var now = time.GetUtcNow();
        if (_recorded.Count >= PruneAt)
        {
            foreach (var (key, at) in _recorded)
            {
                if (now - at >= Window)
                {
                    _recorded.TryRemove(key, out _);
                }
            }
        }

        while (true)
        {
            if (!_recorded.TryGetValue((user, file), out var last))
            {
                if (_recorded.TryAdd((user, file), now))
                {
                    return true;
                }
            }
            else if (now - last < Window)
            {
                return false;
            }
            else if (_recorded.TryUpdate((user, file), now, last))
            {
                return true;
            }
        }
    }

    public void Forget(Guid user, Guid file) => _recorded.TryRemove((user, file), out _);
}
