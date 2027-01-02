using System.Security.Cryptography;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Orders;
using Watchpoint.Portal.Review;
using Watchpoint.Portal.Web;

namespace Watchpoint.Portal.Issuance;

/// <summary>Makes the payload of a licence from the request, the chosen lines of the orders and the licence before (spec LPT §7).</summary>
internal static class LicenceBuilder
{
    /// <summary>
    /// <paramref name="orders"/> are the orders of the chosen lines, the one with the edition first; <paramref name="replaces"/> the licences that this one replaces.
    /// </summary>
    public static Outcome<LicencePayload> Build(
        LicenceRequestDocument request, LicenceContent content, IReadOnlyList<Order> orders, LicenceType type, Organisation customer, Organisation? partner, (string Id, int Version)? before, DateTimeOffset now,
        IEnumerable<string>? replaces = null)
    {
        var issuedAt = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, TimeSpan.Zero);
        if (orders.Select(o => o.Model).Distinct().Count() != 1)
        {
            return Problems.ModelsDiffer;
        }

        var model = Model(orders[0].Model, orders.Max(o => o.Until));
        if (model.TermEnd <= issuedAt || model.ExpiresAt <= issuedAt)
        {
            return Problems.TermOver;
        }

        // An order without a list is good everywhere, so only the lists count, and all of them.
        var lists = orders.Where(o => o.Countries.Count > 0).Select(o => o.Countries).ToList();
        var countries = lists.Count == 0 ? null : lists.Skip(1).Aggregate(lists[0].AsEnumerable(), (both, list) => both.Intersect(list, StringComparer.Ordinal)).Order(StringComparer.Ordinal).ToList();
        if (countries is { Count: 0 })
        {
            return Problems.LinesInvalid;
        }

        var id = before?.Id ?? $"LIC-{issuedAt.Year}-{RandomNumberGenerator.GetInt32(1_000_000_000):D9}";
        var replaced = (replaces ?? []).Where(other => other != id).Distinct(StringComparer.Ordinal).Take(LicencePayload.MostReplaced).ToList();
        return new LicencePayload(
            id,
            (before?.Version ?? 0) + 1,
            issuedAt,
            new CustomerInfo(customer.Reference, customer.Name),
            partner is null ? null : new PartnerInfo(partner.Reference, partner.Name),
            new SiteInfo(request.Site.Name, request.Site.InstallationId),
            type,
            request.Nodes,
            model,
            content.Edition,
            content.Quotas,
            content.Features,
            new LicenceConstraints(null, countries),
            replaced.Count == 0 ? null : replaced);
    }

    // The last day counts whole.
    private static LicenceModel Model(LicenceModelKind kind, DateOnly until)
    {
        var end = new DateTimeOffset(until, new TimeOnly(23, 59, 59), TimeSpan.Zero);
        return kind switch
        {
            LicenceModelKind.Perpetual => new LicenceModel(kind, SupportUntil: until),
            LicenceModelKind.Subscription => new LicenceModel(kind, TermEnd: end),
            _ => new LicenceModel(kind, ExpiresAt: end),
        };
    }
}
