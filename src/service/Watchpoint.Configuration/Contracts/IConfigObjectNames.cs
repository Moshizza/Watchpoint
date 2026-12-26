using Watchpoint.Kernel.Ids;

namespace Watchpoint.Configuration.Contracts;

/// <summary>The name of a configuration object, for a reader.</summary>
/// <param name="Name">The name in the reader's language.</param>
/// <param name="Deleted">Whether the object is gone: the name is the last one that was published.</param>
public sealed record ConfigObjectName(string Name, bool Deleted);

/// <summary>Names of configuration objects where only their ids are kept, e.g. in the audit trail (spec CFG §7.5).</summary>
public interface IConfigObjectNames
{
    /// <summary>
    /// Finds the names of objects in one call. Only of those the reader may view; of a deleted one only for a reader who may view its type on the whole
    /// site, and never of a deleted person.
    /// </summary>
    /// <param name="reader">Who reads them.</param>
    /// <param name="language">The language, e.g. <c>fr</c>.</param>
    /// <param name="objects">The objects.</param>
    /// <param name="ct">Cancels the search.</param>
    /// <returns>The names; objects without one, unknown ones and those the reader may not view are absent.</returns>
    Task<IReadOnlyDictionary<ConfigObjectRef, ConfigObjectName>> ResolveAsync(UserId reader, string language, IReadOnlyCollection<ConfigObjectRef> objects, CancellationToken ct);
}
