using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Model.Internal;

/// <summary>
/// The resources the catalog has now. <see cref="TypeCatalog.Resources"/> are those of one revision: a service that lives as long as the node must not
/// keep them, or it would never see the texts and symbols of a package registered later.
/// </summary>
/// <param name="catalog">The catalog.</param>
internal sealed class CurrentTypeResources(TypeCatalog catalog) : ITypeResources
{
    public ReadOnlyMemory<byte> GetTranslationBundle(string culture, out string etag) => catalog.Resources.GetTranslationBundle(culture, out etag);

    public Result<ReadOnlyMemory<byte>> GetSymbol(string symbolId, OverallState state) => catalog.Resources.GetSymbol(symbolId, state);

    public IReadOnlyList<string> ListSymbols() => catalog.Resources.ListSymbols();
}
