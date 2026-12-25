using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Health.Contracts;

/// <summary>Error factories of the health module (spec HLT §10).</summary>
public static class HealthErrors
{
    /// <summary>The code of <see cref="ThresholdsInvalid"/>.</summary>
    public const string ThresholdsInvalidCode = "health.thresholds.invalid";

    /// <summary>No item exists with the given id.</summary>
    /// <param name="id">The item id.</param>
    /// <returns>The error.</returns>
    public static Error ItemNotFound(string id) => Error.NotFound("health.item.not_found", ("id", id));

    /// <summary>No bundle or pending preview with this id is available to the caller.</summary>
    /// <param name="id">The bundle id.</param>
    /// <returns>The error.</returns>
    public static Error BundleNotFound(Guid id) => Error.NotFound("health.bundle.not_found", ("id", id));

    /// <summary>The stream has no replacement of that generation left to acknowledge.</summary>
    /// <param name="stream">The stream name.</param>
    /// <returns>The error.</returns>
    public static Error LogReplacementNotFound(string stream) => Error.NotFound("health.log_replacement.not_found", ("stream", stream));

    /// <summary>The bundle is over 2 GB: narrow the time range.</summary>
    /// <param name="bytes">The estimated size.</param>
    /// <returns>The error.</returns>
    public static Error BundleTooLarge(long bytes) => Error.Create(ErrorKind.Validation, "health.bundle.too_large", ("bytes", bytes));

    /// <summary>The thresholds document is invalid.</summary>
    /// <param name="fields">The problems, one per offending field.</param>
    /// <returns>The error.</returns>
    public static Error ThresholdsInvalid(IReadOnlyList<FieldError> fields) => Error.Validation(ThresholdsInvalidCode, fields);

    /// <summary>A field problem of the thresholds document.</summary>
    /// <param name="path">The JSON pointer of the field.</param>
    /// <param name="reason">The reason code suffix, e.g. <c>unknown_metric</c>.</param>
    /// <param name="args">The arguments.</param>
    /// <returns>The field error.</returns>
    internal static FieldError Field(string path, string reason, params (string Key, object? Value)[] args) =>
        FieldError.Create(path, ErrorCode.FromTrusted($"health.thresholds.{reason}"), args);
}
