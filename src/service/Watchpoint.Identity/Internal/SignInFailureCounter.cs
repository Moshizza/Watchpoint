using Watchpoint.Identity.Contracts;

namespace Watchpoint.Identity.Internal;

/// <summary>Counts refused sign-ins in one bucket per minute, over the last hour.</summary>
internal sealed class SignInFailureCounter(TimeProvider time) : IIdentityStatistics
{
    private const int Minutes = 60;
    private readonly long[] _minute = new long[Minutes];
    private readonly long[] _count = new long[Minutes];
    private readonly Lock _gate = new();

    public void Add()
    {
        var now = Now();
        lock (_gate)
        {
            var slot = (int)(now % Minutes);
            if (_minute[slot] != now)
            {
                _minute[slot] = now;
                _count[slot] = 0;
            }

            _count[slot]++;
        }
    }

    public long FailedSignInsLastHour()
    {
        var now = Now();
        lock (_gate)
        {
            long total = 0;
            for (var i = 0; i < Minutes; i++)
            {
                total += now - _minute[i] < Minutes ? _count[i] : 0;
            }

            return total;
        }
    }

    private long Now() => time.GetUtcNow().ToUnixTimeSeconds() / Minutes;
}
