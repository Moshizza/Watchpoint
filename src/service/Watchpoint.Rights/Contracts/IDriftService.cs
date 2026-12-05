using Watchpoint.Kernel.Ids;

namespace Watchpoint.Rights.Contracts;

/// <summary>How a user's grants relate to the template they were copied from (spec RGT §9).</summary>
public enum DriftStatus
{
    /// <summary>No grant comes from a template.</summary>
    NotFromTemplate,

    /// <summary>The user has what the template gives.</summary>
    InSync,

    /// <summary>The template changed since the copy.</summary>
    TemplateChanged,

    /// <summary>The copied grants were changed or removed, or manual grants were added afterwards.</summary>
    ModifiedManually,

    /// <summary>Both.</summary>
    TemplateChangedAndModified,
}

/// <summary>The drift of a user (spec RGT §9).</summary>
/// <param name="Status">The status.</param>
/// <param name="Template">The template of the latest copy.</param>
/// <param name="LastOperation">The latest copy from that template.</param>
/// <param name="ManualAdditions">Manual grants added after the copy.</param>
/// <param name="MissingFromTemplate">Grants the template gives that the user does not have.</param>
/// <param name="ChangedFromTemplate">Copied grants the user still has in another form, or that the template no longer gives.</param>
public sealed record DriftInfo(DriftStatus Status, UserId? Template, Guid? LastOperation, int ManualAdditions, int MissingFromTemplate, int ChangedFromTemplate)
{
    /// <summary>Gets the drift of a user with no template.</summary>
    public static DriftInfo None { get; } = new(DriftStatus.NotFromTemplate, null, null, 0, 0, 0);
}

/// <summary>The drift indicator (spec RGT §9): shown in user lists with a "re-apply" action.</summary>
public interface IDriftService
{
    /// <summary>Gets the drift of a user; cached, recomputed when the rights of the user or the template change.</summary>
    /// <param name="user">The user.</param>
    /// <returns>The drift.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Name fixed by spec RGT §9.")]
    DriftInfo Get(UserId user);

    /// <summary>Gets the drift of several users.</summary>
    /// <param name="users">The users.</param>
    /// <returns>The drift per user.</returns>
    IReadOnlyDictionary<UserId, DriftInfo> GetMany(IReadOnlyCollection<UserId> users);
}
