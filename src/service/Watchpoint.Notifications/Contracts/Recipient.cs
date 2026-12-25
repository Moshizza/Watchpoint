using Watchpoint.Kernel.Ids;

namespace Watchpoint.Notifications.Contracts;

/// <summary>A delivery channel (spec NOT §4).</summary>
public enum ChannelKind
{
    /// <summary>E-mail (SMTP).</summary>
    Email,

    /// <summary>SMS (T5.05).</summary>
    Sms,

    /// <summary>Webhook (HTTP POST).</summary>
    Webhook,

    /// <summary>Mobile push (M10, PSH).</summary>
    Push,
}

/// <summary>Who a request is addressed to (spec NOT §4).</summary>
public abstract record RecipientRef
{
    private RecipientRef()
    {
    }

    /// <summary>A user (only enabled persons receive notifications).</summary>
    /// <param name="Id">The user.</param>
    public sealed record User(UserId Id) : RecipientRef;

    /// <summary>The members of a user group.</summary>
    /// <param name="Id">The group.</param>
    public sealed record Group(UserGroupId Id) : RecipientRef;

    /// <summary>An external contact.</summary>
    /// <param name="Id">The contact.</param>
    public sealed record Contact(ContactId Id) : RecipientRef;

    /// <summary>Who is on duty in an on-call roster, or its fallback (spec NOT §10).</summary>
    /// <param name="Id">The roster.</param>
    /// <param name="Step">For a new or escalated alarm: call one after the other, the next one after this time without an acknowledgement;
    /// <see langword="null"/> calls all of them at once.</param>
    public sealed record Roster(RosterId Id, TimeSpan? Step = null) : RecipientRef;

    /// <summary>An ad-hoc address (e-mail address, webhook endpoint instance id); permission-limited.</summary>
    /// <param name="Channel">The channel.</param>
    /// <param name="Value">The address.</param>
    public sealed record Address(ChannelKind Channel, string Value) : RecipientRef;
}

/// <summary>Identifier of an external contact.</summary>
/// <param name="Value">The UUID.</param>
[System.Text.Json.Serialization.JsonConverter(typeof(Internal.GuidIdConverter<ContactId>))]
public readonly record struct ContactId(Guid Value)
{
    /// <summary>Creates a new identifier (UUID v7).</summary>
    /// <returns>The identifier.</returns>
    public static ContactId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public override string ToString() => Value.ToString();
}

/// <summary>Identifier of an on-call roster.</summary>
/// <param name="Value">The UUID.</param>
[System.Text.Json.Serialization.JsonConverter(typeof(Internal.GuidIdConverter<RosterId>))]
public readonly record struct RosterId(Guid Value)
{
    /// <summary>Creates a new identifier (UUID v7).</summary>
    /// <returns>The identifier.</returns>
    public static RosterId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public override string ToString() => Value.ToString();
}

/// <summary>Identifier of a subscription.</summary>
/// <param name="Value">The UUID.</param>
[System.Text.Json.Serialization.JsonConverter(typeof(Internal.GuidIdConverter<SubscriptionId>))]
public readonly record struct SubscriptionId(Guid Value)
{
    /// <summary>Creates a new identifier (UUID v7).</summary>
    /// <returns>The identifier.</returns>
    public static SubscriptionId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public override string ToString() => Value.ToString();
}
