using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Notifications.Contracts.Push;

/// <summary>Who delivers to a phone.</summary>
public enum PushPlatform
{
    /// <summary>Apple.</summary>
    Apns,

    /// <summary>Google.</summary>
    Fcm,
}

/// <summary>What an app says when it registers its phone.</summary>
/// <param name="Platform">Who delivers to it.</param>
/// <param name="DeviceToken">The token that the app got from Apple or Google.</param>
/// <param name="AppBundle">The app.</param>
/// <param name="Language">The language of the phone: <c>en</c>, <c>fr</c> or <c>ar</c>.</param>
/// <param name="Id">The phone, when it was registered before.</param>
public sealed record PushPhoneRegistration(PushPlatform Platform, string DeviceToken, string AppBundle, string Language, Guid? Id = null);

/// <summary>What the app gets for it, over its signed-in connection and only once.</summary>
/// <param name="Id">The phone.</param>
/// <param name="Key">The key with which the phone reads its messages (spec PSH §4.1).</param>
/// <param name="Pending">Whether the relay does not know the phone yet ("push pending"); the node goes on trying.</param>
public sealed record PushPhoneKey(Guid Id, string Key, bool Pending);

/// <summary>A phone of a user.</summary>
/// <param name="Id">The phone.</param>
/// <param name="Platform">Who delivers to it.</param>
/// <param name="RegisteredAt">When it was registered.</param>
/// <param name="Pending">Whether the relay does not know it yet.</param>
/// <param name="Problem">The code of the last error, while it is pending.</param>
public sealed record PushPhone(Guid Id, PushPlatform Platform, DateTimeOffset RegisteredAt, bool Pending, string? Problem);

/// <summary>The phones that get messages (spec PSH §4). When a user is deleted or switched off, their phones go by themselves.</summary>
public interface IPushPhones
{
    /// <summary>Registers a phone for a user, or registers it anew. A phone belongs to one user: the last one who signed in.</summary>
    /// <param name="user">The user.</param>
    /// <param name="phone">The phone.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The phone's id and its key.</returns>
    Task<Result<PushPhoneKey>> RegisterAsync(UserId user, PushPhoneRegistration phone, CancellationToken ct);

    /// <summary>Removes a phone of a user, here and at the relay.</summary>
    /// <param name="user">The user.</param>
    /// <param name="phone">The phone.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether the user had it.</returns>
    Task<bool> RemoveAsync(UserId user, Guid phone, CancellationToken ct);

    /// <summary>Lists the phones of a user.</summary>
    /// <param name="user">The user.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The phones, the oldest first.</returns>
    Task<IReadOnlyList<PushPhone>> ListAsync(UserId user, CancellationToken ct);
}
