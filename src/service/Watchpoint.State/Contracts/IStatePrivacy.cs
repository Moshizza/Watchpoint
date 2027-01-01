namespace Watchpoint.State.Contracts;

/// <summary>The live state and the requests about one person (spec STA §6.7, HIS §12).</summary>
public interface IStatePrivacy
{
    /// <summary>
    /// Clears the personal data of every property whose value refers to a person, on whichever node the partition runs. Repeating it is harmless.
    /// </summary>
    /// <param name="person">The reference the access system gives, of a holder or a credential.</param>
    /// <param name="ct">Cancels waiting.</param>
    /// <returns>How many properties were cleared.</returns>
    /// <exception cref="Watchpoint.Pipeline.Contracts.PipelineException">A partition did not take it, or did not confirm it: repeat the request.</exception>
    Task<int> EraseSubjectAsync(string person, CancellationToken ct);
}
