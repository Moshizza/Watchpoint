namespace Watchpoint.Audit.Contracts;

/// <summary>Who reads the audit trail: names of objects are given only as far as the reader may see the objects (spec AUD §7).</summary>
/// <param name="User">The user.</param>
/// <param name="Language">The language tag, e.g. <c>fr</c>.</param>
public sealed record AuditReader(Guid User, string Language);

/// <summary>The name of an audited object.</summary>
/// <param name="Name">The name, or the last one of an object that is gone.</param>
/// <param name="Deleted">Whether the object is gone.</param>
public sealed record AuditObjectLabel(string Name, bool Deleted);

/// <summary>Resolves labels when audit entries are read: audit rows keep ids only, so a privacy erase never touches them (spec AUD §13).</summary>
public interface IAuditLabelResolver
{
    /// <summary>Resolves the labels of the objects of a page, in one call.</summary>
    /// <param name="objects">Objects with an id.</param>
    /// <param name="reader">Who reads them.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Labels by <c>(type, id)</c>; unknown objects and those the reader may not see are absent.</returns>
    ValueTask<IReadOnlyDictionary<(string Type, Guid Id), AuditObjectLabel>> ResolveAsync(
        IReadOnlyCollection<(string Type, Guid Id)> objects, AuditReader reader, CancellationToken ct);

    /// <summary>The localised label of an action (translation key <c>audit.action.&lt;module&gt;.&lt;verb&gt;</c>).</summary>
    /// <param name="action">The action.</param>
    /// <param name="language">The language tag, e.g. <c>fr</c>.</param>
    /// <returns>The label.</returns>
    string ActionLabel(AuditAction action, string language);
}
