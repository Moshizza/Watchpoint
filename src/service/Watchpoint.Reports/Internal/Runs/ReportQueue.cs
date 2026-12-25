using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Reports.Contracts;

namespace Watchpoint.Reports.Internal.Runs;

/// <summary>One report at a time per node, in the order they came; a full queue refuses, and one person cannot fill it alone.</summary>
internal sealed class ReportQueue : IDisposable
{
    /// <summary>The most reports of a node, the one being made included.</summary>
    public const int MaxReports = 21;

    /// <summary>The most of one person.</summary>
    public const int MaxPerPerson = 3;

    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly Dictionary<UserId, int> _people = [];
    private readonly Lock _gate = new();

    public void Dispose() => _turn.Dispose();

    /// <summary>Takes a place.</summary>
    /// <param name="person">Who.</param>
    /// <returns>The place, to be disposed when the report is done; or why there is none.</returns>
    public Result<Place> Enter(UserId person)
    {
        lock (_gate)
        {
            var own = _people.GetValueOrDefault(person);
            if (own >= MaxPerPerson)
            {
                return ReportErrors.Busy();
            }

            if (_people.Values.Sum() >= MaxReports)
            {
                return ReportErrors.QueueFull(MaxReports - 1);
            }

            _people[person] = own + 1;
            return new Place(this, person);
        }
    }

    /// <summary>A place for a report of a schedule. These wait one at a time, so they take no place from the people.</summary>
    public Place EnterScheduled() => new(this, null);

    /// <summary>A place in the queue.</summary>
    internal sealed class Place(ReportQueue queue, UserId? person) : IDisposable
    {
        private bool _running;
        private bool _left;

        /// <summary>Waits for the turn.</summary>
        public async Task WaitAsync(CancellationToken ct)
        {
            await queue._turn.WaitAsync(ct).ConfigureAwait(false);
            _running = true;
        }

        public void Dispose()
        {
            lock (queue._gate)
            {
                if (_left)
                {
                    return;
                }

                _left = true;
                if (person is { } who && --queue._people[who] == 0)
                {
                    queue._people.Remove(who);
                }
            }

            if (_running)
            {
                queue._turn.Release();
            }
        }
    }
}
