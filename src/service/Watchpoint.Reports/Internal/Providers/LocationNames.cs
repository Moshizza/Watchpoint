using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;
using Watchpoint.Reports.Internal.Execution;

namespace Watchpoint.Reports.Internal.Providers;

/// <summary>Names of locations with those above them, the site left out: <c>Building A / Floor 1</c>.</summary>
internal sealed class LocationNames(IRegistryReader registry) : IReportNames
{
    private static readonly PermissionCode _view = PermissionCode.FromTrusted("operate.devices.view");

    public LocalizedName Site => registry.Site.Name;

    /// <summary>The name, or <see langword="null"/> for no location or one that was deleted.</summary>
    public string? NameOf(Guid? id, string culture)
    {
        if (id is not { } value || !registry.GetLocation(LocationId.From(value)).TryGetValue(out var own, out _))
        {
            return null;
        }

        var path = registry.GetAncestors(own.Id).Append(own).ToList();
        return string.Join(" / ", (path.Count > 1 && path[0].ParentId is null ? path.Skip(1) : path).Select(l => l.Name.Resolve(culture)));
    }

    public async Task<IReadOnlyList<string>> LocationsAsync(IReadOnlyList<LocationId> ids, ICurrentUser reader, string culture, CancellationToken ct)
    {
        var scope = await reader.GetVisibleScopeAsync(_view, ct).ConfigureAwait(false);
        return [.. ids.Where(id => scope.IsEverything || scope.Locations?.Contains(id) == true).Select(id => NameOf(id.Value, culture)).OfType<string>()];
    }
}
