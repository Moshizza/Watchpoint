using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Orders;

namespace Watchpoint.Portal.Review;

/// <summary>What the lines of orders give together: one edition with its quotas, and what was bought on top.</summary>
internal sealed record LicenceContent(string Edition, LicenceQuotas Quotas, IReadOnlyList<string> Features)
{
    /// <summary>The content of the lines, or <see langword="null"/> when they do not have exactly one edition.</summary>
    public static LicenceContent? From(IReadOnlyCollection<OrderItem> items)
    {
        var editions = items.Where(i => i.Kind == ItemKind.Edition).Select(i => i.Value!).ToList();
        if (editions is not [var edition])
        {
            return null;
        }

        var included = Editions.ResolveQuotas(edition, new LicenceQuotas());
        int Sum(ItemKind kind, decimal? start) => (int)Math.Min((start ?? 0) + items.Where(i => i.Kind == kind).Sum(i => (long)i.Quantity), int.MaxValue);
        return new LicenceContent(
            edition,
            new LicenceQuotas(
                Sum(ItemKind.DeviceUnits, included.DeviceUnits),
                Sum(ItemKind.DesktopSeats, included.DesktopSeats),
                Sum(ItemKind.WebSeats, included.WebSeats),
                Sum(ItemKind.MobileUsers, included.MobileUsers),
                Sum(ItemKind.Nodes, included.Nodes),
                Sum(ItemKind.RemoteHosts, included.RemoteHosts)),
            [.. Editions.ResolveFeatures(edition, [.. items.Where(i => i.Kind == ItemKind.Feature).Select(i => i.Value!)]).Order(StringComparer.Ordinal)]);
    }

    /// <summary>The names of what a site uses more of than this.</summary>
    public IReadOnlyList<string> ExceededBy(RequestUsage usage) =>
    [
        .. new (string Name, decimal? Used, decimal? Bought)[]
        {
            ("deviceUnits", usage.DeviceUnits, Quotas.DeviceUnits), ("desktopSeats", usage.DesktopSeats, Quotas.DesktopSeats), ("webSeats", usage.WebSeats, Quotas.WebSeats),
            ("mobileUsers", usage.MobileUsers, Quotas.MobileUsers), ("nodes", usage.Nodes, Quotas.Nodes), ("remoteHosts", usage.RemoteHosts, Quotas.RemoteHosts),
        }.Where(q => q.Used > q.Bought).Select(q => q.Name),
        .. (usage.Features ?? []).Except(Features, StringComparer.Ordinal),
    ];
}
