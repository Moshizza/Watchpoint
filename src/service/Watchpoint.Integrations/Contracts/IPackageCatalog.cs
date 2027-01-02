using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Documents;

namespace Watchpoint.Integrations.Contracts;

/// <summary>The integration packages of the node (spec IRT §4.2). Thread-safe; readers see a consistent snapshot.</summary>
public interface IPackageCatalog
{
    /// <summary>Lists every known package version, invalid ones included.</summary>
    /// <returns>The packages, ordered by id then version.</returns>
    IReadOnlyList<PackageInfo> List();

    /// <summary>Gets a package version.</summary>
    /// <param name="id">The package id.</param>
    /// <param name="version">The version.</param>
    /// <returns>The package, or <c>irt.package.not_found</c>.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Name fixed by spec IRT §4.2.")]
    Result<PackageInfo> Get(PackageId id, SemVersion version);

    /// <summary>Gets the highest active version of a package.</summary>
    /// <param name="id">The package id.</param>
    /// <returns>The package, or <c>irt.package.not_found</c>.</returns>
    Result<PackageInfo> GetLatestActive(PackageId id);

    /// <summary>Writes a <c>.wpkg</c> into the user folder and verifies it.</summary>
    /// <param name="wpkg">The archive.</param>
    /// <param name="fileName">The file name (<c>name.wpkg</c>, no folder).</param>
    /// <param name="actor">The user installing the package.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>
    /// The verification result (state <see cref="PackageState.Invalid"/> with problems when a check failed), or
    /// <c>irt.package.file_name_invalid</c> / <c>irt.package.unsafe_archive</c> when the upload itself is refused.
    /// </returns>
    Task<Result<PackageInfo>> InstallAsync(Stream wpkg, string fileName, UserId actor, CancellationToken ct);

    /// <summary>Enables or disables a package version; disabling stops its connections.</summary>
    /// <param name="id">The package id.</param>
    /// <param name="version">The version.</param>
    /// <param name="enabled">The new state.</param>
    /// <param name="actor">The user.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success, <c>irt.package.not_found</c> or <c>irt.package.not_active</c> (invalid package).</returns>
    Task<Result> SetEnabledAsync(PackageId id, SemVersion version, bool enabled, UserId actor, CancellationToken ct);

    /// <summary>Gets the settings schema of a connector.</summary>
    /// <param name="id">The package id.</param>
    /// <param name="version">The version.</param>
    /// <param name="serverType">The connector's server type.</param>
    /// <returns>The schema, or <c>irt.package.not_found</c>.</returns>
    Result<ConnectionSettingsSchema> GetSettingsSchema(PackageId id, SemVersion version, string serverType);

    /// <summary>Gets the settings migrations of a connector (SCM §5.3).</summary>
    /// <param name="id">The package id.</param>
    /// <param name="version">The version.</param>
    /// <param name="serverType">The connector's server type.</param>
    /// <returns>The migrations (empty when it declares none), or <c>irt.package.not_found</c>.</returns>
    Result<IReadOnlyList<SettingsMigrationDoc>> GetSettingsMigrations(PackageId id, SemVersion version, string serverType);

    /// <summary>Gets the alarm rule templates of the active packages, of each package those of its highest active version.</summary>
    /// <returns>The templates, ordered by package.</returns>
    IReadOnlyList<PackageRuleTemplate> ListRuleTemplates() => [];

    /// <summary>Raised after a package was added, changed state or was removed.</summary>
    event EventHandler<PackageChangedEventArgs>? Changed;

    /// <summary>Why a connection on the version cannot start on this node (spec IRT §4.6).</summary>
    /// <param name="id">The package id.</param>
    /// <param name="version">The version.</param>
    /// <returns>Why, or <see langword="null"/> when the version is usable or this catalogue cannot tell.</returns>
    PackageAbsence? WhyNotActive(PackageId id, SemVersion version) => null;
}

/// <summary>Why a package version is not usable on this node.</summary>
/// <param name="Reason">
/// <see cref="Fetching"/>, <see cref="Refused"/>, <see cref="Platform"/>, <see cref="Disabled"/> or <see cref="Missing"/>.
/// </param>
/// <param name="Code">The verification code of a refused package.</param>
public sealed record PackageAbsence(string Reason, string? Code = null)
{
    /// <summary>The site has it; this node is still getting it.</summary>
    public const string Fetching = "packageFetching";

    /// <summary>This node's verification refuses it.</summary>
    public const string Refused = "packageRefused";

    /// <summary>It does not run on this node's platform.</summary>
    public const string Platform = "packagePlatform";

    /// <summary>It was disabled.</summary>
    public const string Disabled = "packageDisabled";

    /// <summary>This node does not have it and nothing is coming.</summary>
    public const string Missing = "packageUnavailable";
}
