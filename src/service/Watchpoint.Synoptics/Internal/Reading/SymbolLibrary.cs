using Watchpoint.Configuration.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;
using Watchpoint.Synoptics.Contracts;

namespace Watchpoint.Synoptics.Internal.Reading;

/// <summary>A site symbol: a drawing somebody uploaded.</summary>
internal sealed record SiteSymbol(Guid File, string Name, string ContentType);

/// <summary>A smart symbol of the site (§10), and how many published plans use it, of those the caller may know of.</summary>
internal sealed record SmartSymbol(Guid Id, string Name, int Plans);

/// <summary>What an editor chooses symbols from (spec SYN §9.2), and whether the caller may change the smart symbols of the site.</summary>
internal sealed record Symbols(IReadOnlyList<string> Types, IReadOnlyList<SiteSymbol> Site, IReadOnlyList<SmartSymbol> Smart, bool ChangesSmart);

/// <summary>The symbols: those of the types (standard and packages), those the site uploaded, and its smart symbols.</summary>
internal sealed class SymbolLibrary(ITypeResources resources, IFileStore files, IFileReferences references, PlanFileAccess access, SynopticDocuments documents, PlanIndex index,
    PlanOpening opening)
{
    /// <summary>A published smart symbol, for whoever looks at plans: it names nothing of the site.</summary>
    public async Task<Result<ConfigDocument>> SmartAsync(Guid id, ISight sight, CancellationToken ct) =>
        sight.Browses() && await documents.LoadAsync(SynopticTypes.SmartSymbol, id, ct).ConfigureAwait(false) is { } symbol
            ? symbol
            : Error.NotFound(SynopticErrors.SymbolNotFound, ("id", id.ToString("D")));

    public async Task<Symbols> ListAsync(string language, UserId user, ISight sight, CancellationToken ct)
    {
        List<SiteSymbol> site = [];
        foreach (var file in await files.ListAsync(SynopticTypes.SymbolCategory, ct).ConfigureAwait(false))
        {
            if (await access.MayReadAsync(file, await references.GetAsync(file.Id, ct).ConfigureAwait(false), user, sight, ct).ConfigureAwait(false))
            {
                site.Add(new SiteSymbol(file.Id.Value, file.Name, file.ContentType));
            }
        }

        List<SmartSymbol> smart = [];
        if (sight.Browses())
        {
            var every = sight.Configures(null, change: false);
            var uses = (await index.AllAsync(ct).ConfigureAwait(false)).Values.Where(p => p.Summary.Symbols.Count > 0 && (every || opening.Opens(p.Summary, sight)))
                .SelectMany(p => p.Summary.Symbols).CountBy(id => id).ToDictionary();
            await foreach (var symbol in documents.ListAsync(SynopticTypes.SmartSymbol, ct).ConfigureAwait(false))
            {
                var name = Bindings.Object(symbol.Content, "name");
                smart.Add(new SmartSymbol(symbol.Ref.Id,
                    name is { } texts ? Bindings.Text(texts, language) ?? texts.EnumerateObject().Select(p => p.Value.GetString()).FirstOrDefault() ?? "" : "",
                    uses.GetValueOrDefault(symbol.Ref.Id)));
            }
        }

        return new Symbols(sight.Browses() ? resources.ListSymbols() : [], site, smart, sight.Configures(null, change: true));
    }
}
