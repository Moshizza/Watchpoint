using Watchpoint.Kernel.Ids;

namespace Watchpoint.Registry.Contracts;

/// <summary>
/// Whether a user may write to the registry where they want to (spec REG §11, RGT §6.2). The permission filter of an endpoint only knows that the user holds
/// <c>config.registry.edit</c> somewhere; this knows where. RGT implements it; without it, only administrators pass the filter. For changes a user asks for,
/// not for what the node does by itself.
/// </summary>
public interface IRegistryWriteAuthorizer
{
    /// <summary>Checks a batch: every change needs a grant for the place the object has now and for the one it gets.</summary>
    /// <param name="user">The user.</param>
    /// <param name="batch">The batch.</param>
    /// <returns><see langword="true"/> when all of it is allowed.</returns>
    bool MayApply(UserId user, RegistryChangeBatch batch);

    /// <summary>Checks a change to something in a location that is not a registry object yet, e.g. a discovered device.</summary>
    /// <param name="user">The user.</param>
    /// <param name="location">The location; <see langword="null"/> when nobody knows it.</param>
    /// <returns><see langword="true"/> when allowed.</returns>
    bool MayWriteAt(UserId user, LocationId? location);
}
