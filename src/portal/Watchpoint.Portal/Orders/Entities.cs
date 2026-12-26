using Watchpoint.Licensing.Format;

namespace Watchpoint.Portal.Orders;

/// <summary>What an ordered product adds to a licence.</summary>
internal enum ItemKind
{
    Edition,
    DeviceUnits,
    DesktopSeats,
    WebSeats,
    MobileUsers,
    Nodes,
    RemoteHosts,
    Feature,
}

/// <summary>A product code of the ERP and what it means for a licence; the staff keeps this table.</summary>
internal sealed class Product
{
    public required string Code { get; init; }

    public required string Name { get; set; }

    public required ItemKind Kind { get; set; }

    /// <summary>The edition's name or the feature's key; <see langword="null"/> for what is counted.</summary>
    public string? Value { get; set; }

    /// <summary>How many one piece gives, e.g. 100 for a pack of 100 device units.</summary>
    public required int Amount { get; set; }

    public DateTimeOffset? DisabledAt { get; set; }
}

internal sealed class Order
{
    public Guid Id { get; init; }

    /// <summary>The order's number in the ERP.</summary>
    public required string Number { get; init; }

    public Guid CustomerId { get; init; }

    /// <summary>The partner who placed the order; <see langword="null"/> when the customer bought directly.</summary>
    public Guid? PartnerId { get; init; }

    public required LicenceModelKind Model { get; init; }

    /// <summary>The last day of support (perpetual), of the term (subscription) or of the licence (the others).</summary>
    public required DateOnly Until { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Who entered it, a person or a service account: that person may not approve a request with it (§6.3).</summary>
    public Guid CreatedBy { get; init; }

    public DateTimeOffset? CancelledAt { get; set; }

    /// <summary>The countries that the licence may be used in; empty when it does not matter.</summary>
    public List<string> Countries { get; init; } = [];

    public List<OrderSite> Sites { get; init; } = [];
}

/// <summary>The part of an order that is for one site. It has the activation code.</summary>
internal sealed class OrderSite
{
    public Guid Id { get; init; }

    public Guid OrderId { get; init; }

    /// <summary>1, 2, 3… within the order.</summary>
    public required int Number { get; init; }

    /// <summary>SHA-256 of the activation code; the code itself is shown once and not kept.</summary>
    public required byte[] CodeHash { get; set; }

    /// <summary>The last group of the code, to recognise it.</summary>
    public required string CodeEnding { get; set; }

    /// <summary>The installation that used the code; from then on it is good for that one only.</summary>
    public string? InstallationId { get; set; }

    public DateTimeOffset? UsedAt { get; set; }

    public List<OrderItem> Items { get; init; } = [];
}

/// <summary>One line, with the meaning its product had when the order came in: a later change of the table changes no order.</summary>
internal sealed class OrderItem
{
    public Guid Id { get; init; }

    public Guid OrderSiteId { get; init; }

    public required int Line { get; init; }

    public required string ProductCode { get; init; }

    public required ItemKind Kind { get; init; }

    public string? Value { get; init; }

    public required int Quantity { get; init; }
}
