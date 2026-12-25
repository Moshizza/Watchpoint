using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Reports.Internal.Execution;

/// <summary>Names shown around the data of a report.</summary>
internal interface IReportNames
{
    /// <summary>Gets the name of the site.</summary>
    LocalizedName Site { get; }

    /// <summary>The names of the locations of a parameter that the reader may see; the others are left out.</summary>
    Task<IReadOnlyList<string>> LocationsAsync(IReadOnlyList<LocationId> ids, ICurrentUser reader, string culture, CancellationToken ct);

    /// <summary>The names of the devices of a parameter that the reader may see; the others are left out.</summary>
    Task<IReadOnlyList<string>> DevicesAsync(IReadOnlyList<DeviceId> ids, ICurrentUser reader, string culture, CancellationToken ct);
}
