using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;

namespace Watchpoint.Licensing.Internal.Enforcement;

/// <summary>
/// Admission of a new connection (spec LIC §10): none while restricted, and only of a package whose feature the licence
/// includes; the trial includes any two. Existing connections are never asked: not at a start, an update or an upgrade.
/// </summary>
internal sealed class ConnectionGuard(LicenceGuard guard, Func<IReadOnlyCollection<string>> featuresInUse) : IConnectionAdmission
{
    public const int TrialIntegrations = 2;

    public Result Admit(PackageInfo package, string serverType)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (guard.Closed)
        {
            return Error.Create(ErrorKind.Unprocessable, LicensingErrors.Restricted);
        }

        if (Feature(package) is not { } feature || guard.Includes(feature))
        {
            return Result.Success();
        }

        if (guard.InTrial)
        {
            var used = featuresInUse();
            if (used.Contains(feature) || used.Count < TrialIntegrations)
            {
                return Result.Success();
            }
        }

        return Error.Create(ErrorKind.Unprocessable, LicensingErrors.FeatureMissing, ("feature", feature));
    }

    /// <summary>The feature a package needs, or <see langword="null"/> for an included one.</summary>
    public static string? Feature(PackageInfo package) =>
        package.Licence is { FeatureKey: { Length: > 0 } key } && !string.Equals(package.Licence.Class, "included", StringComparison.OrdinalIgnoreCase)
            ? key.StartsWith("int.", StringComparison.Ordinal) ? key : "int." + key
            : null;
}
