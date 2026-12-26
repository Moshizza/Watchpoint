namespace Watchpoint.Portal.Review;

/// <summary>A line of an order that a person chose for the licence of a request.</summary>
internal sealed class RequestLine
{
    public Guid RequestId { get; init; }

    public Guid OrderItemId { get; init; }
}

internal sealed class RequestComment
{
    public Guid Id { get; init; }

    public Guid RequestId { get; init; }

    public Guid AuthorId { get; init; }

    public DateTimeOffset At { get; init; }

    public required string Text { get; init; }

    /// <summary>For the team only; customers and partners never see it.</summary>
    public required bool Internal { get; init; }
}

/// <summary>One hash of the hardware in a request, to find the same hardware at another installation.</summary>
internal sealed class RequestHardware
{
    public Guid RequestId { get; init; }

    public required string NodeId { get; init; }

    public required string Component { get; init; }

    public required string Hash { get; init; }
}
