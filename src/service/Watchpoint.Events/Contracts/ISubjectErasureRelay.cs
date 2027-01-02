namespace Watchpoint.Events.Contracts;

/// <summary>Tells the other sites that have data of this one that a person is erased here (spec HIS §12, FED §7); implemented by FED.</summary>
public interface ISubjectErasureRelay
{
    /// <summary>Keeps the erase until each of them has confirmed it. What they delete is everything from up to the moment of this call.
    /// Called before anything is erased here, so that an erase that is done is never one that they are not told of, and again when all is erased, for what came meanwhile.</summary>
    /// <param name="person">The reference of the person in the access system.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many other sites have to confirm it.</returns>
    Task<int> KeepAsync(string person, CancellationToken ct);
}
