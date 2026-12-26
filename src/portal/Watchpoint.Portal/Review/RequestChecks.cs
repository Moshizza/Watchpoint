using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Orders;
using Watchpoint.Portal.Requests;
using Watchpoint.Portal.Sites;
using Watchpoint.Portal.Storage;

namespace Watchpoint.Portal.Review;

/// <summary>What a reviewer should look at (spec LPT §6.2). It never decides anything.</summary>
internal enum CheckKind
{
    /// <summary>The site uses more than was ordered; the values are the quotas and features.</summary>
    UsageAboveOrder,

    /// <summary>The hardware has a licence at another installation; the values are the installations.</summary>
    HardwareElsewhere,

    /// <summary>More than two moves to other hardware in 12 months; the value is their number.</summary>
    ManyRehosts,

    /// <summary>The site says a country that the order is not for; the value is the country.</summary>
    CountryNotInOrder,

    /// <summary>The last check-ins came from several addresses; the value is their number.</summary>
    SeveralAddresses,

    /// <summary>The site runs a version below <c>Portal:OldestVersion</c>; the value is the version.</summary>
    OldVersion,

    /// <summary>The request has another key than the registered one: approving it registers the new one.</summary>
    OtherKey,
}

internal sealed record CheckView(CheckKind Kind, IReadOnlyList<string> Values);

/// <summary>Computes the checks when somebody of the staff reads a request, so they tell how things are now.</summary>
internal sealed class RequestChecks(PortalDbContext db, IOptions<PortalOptions> options, TimeProvider time)
{
    private const int RehostsAYear = 2;
    private static readonly RequestStatus[] _licensed = [RequestStatus.Approved, RequestStatus.Issued];

    /// <param name="request">The request.</param>
    /// <param name="installation">Its installation.</param>
    /// <param name="orders">The orders that the lines are from.</param>
    /// <param name="items">The lines chosen for the licence, or those that the installation can have.</param>
    /// <param name="ct">Cancels the work.</param>
    public async Task<IReadOnlyList<CheckView>> RunAsync(LicenceRequest request, Installation installation, IReadOnlyCollection<Order> orders, IReadOnlyCollection<OrderItem> items, CancellationToken ct)
    {
        var document = SiteDocuments.Request(request.Document);
        var checks = new List<CheckView>();
        void Add(CheckKind kind, bool raised, params IEnumerable<string> values)
        {
            if (raised)
            {
                checks.Add(new CheckView(kind, [.. values]));
            }
        }

        // With several editions among the lines nobody chose yet, which one counts is not known.
        var exceeded = LicenceContent.From(items)?.ExceededBy(document.Usage) ?? [];
        Add(CheckKind.UsageAboveOrder, exceeded.Count > 0, exceeded);

        var elsewhere = await ElsewhereAsync(request, ct);
        Add(CheckKind.HardwareElsewhere, elsewhere.Count > 0, elsewhere);

        var year = time.GetUtcNow().AddMonths(-12);
        var rehosts = await db.Requests.CountAsync(r => r.InstallationId == installation.Id && r.Kind == RequestKind.Rehost && r.ReceivedAt > year && (r.Id == request.Id || _licensed.Contains(r.Status)), ct);
        Add(CheckKind.ManyRehosts, rehosts > RehostsAYear, $"{rehosts}");

        var country = document.Site.Country;
        Add(CheckKind.CountryNotInOrder, country is not null && orders.Any(o => o.Countries.Count > 0 && !o.Countries.Contains(country)), country ?? "");

        var addresses = await db.CheckIns.Where(c => c.InstallationId == installation.Id && c.Address != null).Select(c => c.Address).Distinct().CountAsync(ct);
        Add(CheckKind.SeveralAddresses, addresses > 1, $"{addresses}");

        Add(CheckKind.OldVersion, Number(options.Value.OldestVersion) is { } oldest && !(Number(document.WatchpointVersion) >= oldest), document.WatchpointVersion);
        Add(CheckKind.OtherKey, !request.PublicKey.AsSpan().SequenceEqual(installation.PublicKey));
        return checks;
    }

    // The same rule as the product's (FootprintMatcher): three of the five hashes of one machine.
    private async Task<List<string>> ElsewhereAsync(LicenceRequest request, CancellationToken ct) => await (
        from mine in db.RequestHardware
        join other in db.RequestHardware on new { mine.Component, mine.Hash } equals new { other.Component, other.Hash }
        join licensed in db.Requests on other.RequestId equals licensed.Id
        where mine.RequestId == request.Id && licensed.InstallationId != request.InstallationId && _licensed.Contains(licensed.Status)
        group mine by new { mine.NodeId, other.RequestId, Other = other.NodeId, licensed.InstallationId } into pair
        where pair.Count() >= FootprintMatcher.RequiredMatches
        select pair.Key.InstallationId).Distinct().OrderBy(id => id).Take(10).ToListAsync(ct);

    // "1.4.0-beta.2" counts as 1.4.0.
    private static Version? Number(string? version) => Version.TryParse(version?.Split('-', '+')[0], out var number) ? number : null;
}
