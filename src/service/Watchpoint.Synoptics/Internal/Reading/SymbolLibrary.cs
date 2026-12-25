using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Synoptics.Internal.Reading;

/// <summary>A site symbol: a drawing somebody uploaded.</summary>
internal sealed record SiteSymbol(Guid File, string Name, string ContentType);

/// <summary>A smart symbol of the site (§10).</summary>
internal sealed record SmartSymbol(Guid Id, string Name);

/// <summary>What an editor chooses symbols from (spec SYN §9.2).</summary>
internal sealed record Symbols(IReadOnlyList<string> Types, IReadOnlyList<SiteSymbol> Site, IReadOnlyList<SmartSymbol> Smart);

/// <summary>The symbols: those of the types (standard and packages), those the site uploaded, and its smart symbols.</summary>
internal sealed class SymbolLibrary(ITypeResources resources, IFileStore files, IFileReferences references, PlanFileAccess access, SynopticDocuments documents)
{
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
            await foreach (var symbol in documents.ListAsync(SynopticTypes.SmartSymbol, ct).ConfigureAwait(false))
            {
                var name = Bindings.Object(symbol.Content, "name");
                smart.Add(new SmartSymbol(symbol.Ref.Id,
                    name is { } texts ? Bindings.Text(texts, language) ?? texts.EnumerateObject().Select(p => p.Value.GetString()).FirstOrDefault() ?? "" : ""));
            }
        }

        return new Symbols(sight.Browses() ? resources.ListSymbols() : [], site, smart);
    }
}
