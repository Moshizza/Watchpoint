using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.History.Internal.Privacy;

/// <summary>The personal data retention as the last pass of the purge on this node read it (spec HIS §12), for the live state. Thread-safe.</summary>
internal sealed class PersonalDataLimit : IPersonalDataLimit
{
    private long _ticks;

    public TimeSpan? Limit => Interlocked.Read(ref _ticks) is > 0 and var ticks ? TimeSpan.FromTicks(ticks) : null;

    public void Set(TimeSpan limit) => Interlocked.Exchange(ref _ticks, limit.Ticks);
}
