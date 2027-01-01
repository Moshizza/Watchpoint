using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.History.Contracts;

/// <summary>What a property was, for a reader who is not at the API, e.g. a script (spec HIS §7.1).</summary>
public interface IPropertyHistory
{
    /// <summary>The changes read at most.</summary>
    const int MaxChanges = 5_000;

    /// <summary>
    /// Reads the changes, or the numbers of each span. The right is <c>operate.history.view</c> on the device. Nothing recorded, no such property, one that may hold
    /// personal data and a device the reader may not see all give the same answer.
    /// </summary>
    /// <param name="reader">Who reads.</param>
    /// <param name="query">What; a span has whole seconds.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>
    /// The points by time. A span without a stored value has the count 0 and the number that still held from before, or is missing when that was not known. Or an error of
    /// the range, of too many points, of time, or that there is nothing.
    /// </returns>
    Task<Result<IReadOnlyList<SeriesPoint>>> ReadAsync(ICurrentUser reader, SeriesQuery query, CancellationToken ct);
}
