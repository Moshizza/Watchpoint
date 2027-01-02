using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>
/// How many API calls a script may make (SCR §5): so many pending at once, and so many in a time. The script host counts the pending
/// ones too, but the node does not rely on it.
/// </summary>
/// <param name="time">The clock.</param>
/// <param name="perSecond">The calls each second in the long run.</param>
/// <param name="burst">The calls at once after a quiet time.</param>
internal sealed class CallRates(TimeProvider time, double perSecond = CallRates.PerSecond, int burst = CallRates.Burst)
{
    /// <summary>The calls a script may make each second in the long run.</summary>
    public const int PerSecond = 200;

    /// <summary>The calls it may make at once after a quiet time.</summary>
    public const int Burst = 1_000;

    /// <summary>The scripts kept before it looks for idle ones.</summary>
    public const int Kept = 500;

    private static readonly TimeSpan _minute = TimeSpan.FromMinutes(1);
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Budget> _scripts = [];

    /// <summary>Gets how many scripts it keeps something about.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _scripts.Count;
            }
        }
    }

    /// <summary>Takes a call from what the script has.</summary>
    /// <param name="script">The script.</param>
    /// <param name="cost">What the call takes.</param>
    /// <param name="maxPending">How many calls may be pending.</param>
    /// <returns>Dispose it when the call has ended; or the limit that is reached.</returns>
    public Result<IDisposable> Begin(Guid script, int cost, int maxPending)
    {
        lock (_gate)
        {
            var now = time.GetTimestamp();
            if (!_scripts.TryGetValue(script, out var budget))
            {
                Tidy(now);
                _scripts[script] = budget = new Budget { Left = burst, At = now };
            }

            if (budget.Pending >= maxPending)
            {
                return Error.Create(ErrorKind.TooManyRequests, ScriptErrors.LimitPending, ("max", maxPending));
            }

            budget.Left = Math.Min(burst, budget.Left + (time.GetElapsedTime(budget.At, now).TotalSeconds * perSecond));
            budget.At = now;
            if (budget.Left < cost)
            {
                return Error.Create(ErrorKind.TooManyRequests, ScriptErrors.LimitCalls, ("max", (int)perSecond));
            }

            budget.Left -= cost;
            budget.Pending++;
            return new Ending(this, budget);
        }
    }

    /// <summary>Whether a limit that was just reached is to be told: once a minute for each script.</summary>
    /// <param name="script">The script.</param>
    /// <returns><see langword="true"/> when nobody was told in the last minute.</returns>
    public bool Tells(Guid script)
    {
        lock (_gate)
        {
            var now = time.GetTimestamp();
            if (!_scripts.TryGetValue(script, out var budget) || (budget.Told is { } told && time.GetElapsedTime(told, now) < _minute))
            {
                return false;
            }

            budget.Told = now;
            return true;
        }
    }

    /// <summary>A script that made no call long enough has its whole budget again, as one that never made any: it is not kept.</summary>
    private void Tidy(long now)
    {
        if (_scripts.Count < Kept)
        {
            return;
        }

        foreach (var (script, _) in _scripts.Where(s => s.Value.Pending == 0 && time.GetElapsedTime(s.Value.At, now).TotalSeconds * perSecond >= burst).ToList())
        {
            _scripts.Remove(script);
        }
    }

    private sealed class Budget
    {
        public double Left { get; set; }

        public long At { get; set; }

        public int Pending { get; set; }

        public long? Told { get; set; }
    }

    private sealed class Ending(CallRates owner, Budget budget) : IDisposable
    {
        private bool _ended;

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (!_ended)
                {
                    _ended = true;
                    budget.Pending--;
                }
            }
        }
    }
}
