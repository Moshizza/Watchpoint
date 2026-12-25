using Watchpoint.Storage.Contracts;

namespace Watchpoint.Integrations.Internal.Packages;

/// <summary>The packages as a publish and health see them (spec STO §7.4, IRT §4.6): a publish gets them before it checks anything.</summary>
internal sealed class PackagesPart(PackageCatalog catalog) : ISelfRevisionedPart
{
    public string Part => "Packages";

    public long Revision => catalog.Revision;

    public bool IsBehind => catalog.IsBehind;

    public Task CatchUpAsync(CancellationToken ct) => catalog.CatchUpAsync(ct);
}
