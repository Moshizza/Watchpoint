using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Registry.Contracts;

/// <summary>How a routed quick edit ended (spec CFG §6.4).</summary>
/// <param name="Handled">Whether the router took the change; <see langword="false"/> lets the endpoint apply it directly.</param>
/// <param name="AwaitingApproval">The change waits for an approver (HTTP 202); no version was written.</param>
/// <param name="DraftId">The draft awaiting approval.</param>
/// <param name="Error">The refusal (rights, version conflict, validation problems), when the edit failed.</param>
public sealed record RegistryQuickEditResult(bool Handled, bool AwaitingApproval = false, Guid? DraftId = null, Error? Error = null)
{
    /// <summary>Gets the result of a router that does not take the change.</summary>
    public static RegistryQuickEditResult NotHandled { get; } = new(false);
}

/// <summary>
/// Optional seam that lets the configuration module take over direct registry endpoints as quick edits (spec CFG §6.4): the
/// change becomes a version of the configuration, with approval rules applied. Defined here so that the registry endpoints
/// need no reference to the configuration module; without an implementation they write directly.
/// </summary>
public interface IRegistryQuickEditRouter
{
    /// <summary>Applies a device patch (<c>PATCH /devices/{id}</c>) as a quick edit.</summary>
    /// <param name="id">The device.</param>
    /// <param name="patch">The merge patch.</param>
    /// <param name="expectedVersion">The <c>If-Match</c> version, if the caller sent one.</param>
    /// <param name="actor">The user.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The outcome.</returns>
    Task<RegistryQuickEditResult> PatchDeviceAsync(DeviceId id, DevicePatch patch, long? expectedVersion, UserId actor, CancellationToken ct);

    /// <summary>
    /// Whether a person may write a batch (<c>POST /registry/batch</c>), which makes no version: it takes the permission to publish, and nothing in it may
    /// need a second person.
    /// </summary>
    /// <param name="batch">The batch.</param>
    /// <param name="actor">The user.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The refusal (<c>common.forbidden</c>; <c>config.approval.required</c>: use a draft), or <see langword="null"/>.</returns>
    Task<Error?> RefuseBatchAsync(RegistryChangeBatch batch, UserId actor, CancellationToken ct);

    /// <summary>Records a batch that was written, as a publish is recorded.</summary>
    /// <param name="batch">The batch.</param>
    /// <param name="actor">The user.</param>
    /// <param name="comment">The comment.</param>
    /// <returns>A task.</returns>
    Task BatchAppliedAsync(RegistryChangeBatch batch, UserId actor, string? comment);
}
