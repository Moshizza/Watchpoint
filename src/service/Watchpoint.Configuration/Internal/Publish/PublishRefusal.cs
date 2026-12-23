using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Configuration.Internal.Publish;

/// <summary>What a publish answers when the draft has errors (spec CFG §7.1).</summary>
internal static class PublishRefusal
{
    /// <summary>
    /// The refusal of a draft with errors: <c>config.publish.invalid</c>, or a conflict with the problem's own code when an object cannot go
    /// because others use it (the draft is right, the rest of the configuration is in its way).
    /// </summary>
    /// <param name="draft">The draft.</param>
    /// <param name="problems">Its problems, with at least one error.</param>
    /// <returns>The error.</returns>
    public static Error Of(DraftId draft, IReadOnlyList<Problem> problems)
    {
        var errors = problems.Count(p => p.Severity == ProblemSeverity.Error);
        if (problems.FirstOrDefault(p => p.Severity == ProblemSeverity.Error && ObjectsInUse.Is(p)) is not { } inUse)
        {
            return Error.Create(ErrorKind.Unprocessable, ConfigurationErrors.PublishInvalid, ("draftId", draft.Value), ("errors", errors));
        }

        // The list does not fit the arguments of an error: the API adds it from the draft, for the caller.
        return Error.Create(ErrorKind.Conflict, inUse.Code,
            [("draftId", draft.Value), ("errors", errors), .. inUse.Args.Where(a => a.Value is string or int).Select(a => (a.Key, a.Value))]);
    }
}
