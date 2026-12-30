using Watchpoint.Model.Documents;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Contracts;

/// <summary>Error and problem codes of the integration runtime (spec IRT §12).</summary>
public static class IntegrationErrors
{
#pragma warning disable CS1591 // names are the codes
    public const string PackageNotFound = "irt.package.not_found";
    public const string PackageUnsigned = "irt.package.unsigned";
    public const string PackageSignatureInvalid = "irt.package.signature_invalid";
    public const string PackageUntrustedKey = "irt.package.untrusted_key";
    public const string PackageUnsafeArchive = "irt.package.unsafe_archive";
    public const string PackageHashMismatch = "irt.package.hash_mismatch";
    public const string PackageFileUnlisted = "irt.package.file_unlisted";
    public const string PackageContractUnsupported = "irt.package.contract_unsupported";
    public const string PackageProductTooOld = "irt.package.product_too_old";
    public const string PackagePlatformUnsupported = "irt.package.platform_unsupported";
    public const string PackageConnectorInvalid = "irt.package.connector_invalid";
    public const string PackageNotActive = "irt.package.not_active";
    public const string PackageSharedAssemblyShadowed = "irt.package.shared_assembly_shadowed";
    public const string PackageVersionConflict = "irt.package.version_conflict";
    public const string PackageUnreadable = "irt.package.unreadable";
    public const string PackageFileMissing = "irt.package.file_missing";
    public const string PackageReservedId = "irt.package.reserved_id";

    /// <summary>The store that shares packages between the nodes could not be written (args <c>package</c>, <c>version</c>).</summary>
    public const string PackageNotStored = "irt.package.not_stored";

    /// <summary>Connections use the version (args <c>package</c>, <c>version</c>, <c>count</c>, <c>connections</c>).</summary>
    public const string PackageInUse = "irt.package.in_use";

    /// <summary>A package shipped with the product cannot be removed (args <c>package</c>, <c>version</c>).</summary>
    public const string PackageBuiltin = "irt.package.builtin";

    /// <summary>The version was removed; only an upload brings it back.</summary>
    public const string PackageRemoved = "irt.package.removed";
    public const string PackageFileNameInvalid = "irt.package.file_name_invalid";
    public const string ConnectionNotFound = "irt.connection.not_found";

    /// <summary>The connection is not deleted without its servers and devices (args <c>servers</c>, <c>devices</c>).</summary>
    public const string ConnectionNotEmpty = "irt.connection.not_empty";
    public const string ConnectionIsolationRequired = "irt.connection.isolation_required";
    public const string HostUnavailable = "irt.host.unavailable";
    public const string ConnectionNotRunning = "irt.connection.not_running";
    public const string StoreLimit = "irt.store.limit";
    public const string InventoryTypeUnknown = "irt.inventory.type_unknown";
    public const string ServerTypeUnknown = "irt.connection.server_type_unknown";

    /// <summary>A settings migration of the target version does not apply (args <c>to</c>, <c>operation</c>, <c>op</c>).</summary>
    public const string UpgradeMigrationFailed = "irt.upgrade.migration_failed";

    /// <summary>The connection is being upgraded: it cannot be changed until the upgrade ends (arg <c>connection</c>).</summary>
    public const string UpgradeInProgress = "irt.upgrade.in_progress";

    /// <summary>No such bulk upgrade (arg <c>batch</c>).</summary>
    public const string UpgradeBatchNotFound = "irt.upgrade.batch_not_found";

    /// <summary>The bulk upgrade is no longer in a state that allows this (args <c>batch</c>, <c>status</c>).</summary>
    public const string UpgradeBatchNotOpen = "irt.upgrade.batch_not_open";

    /// <summary>The connections of a bulk upgrade belong to one package.</summary>
    public const string UpgradeMixedPackages = "irt.upgrade.mixed_packages";

    /// <summary>The connection chosen to try first is not connected, or none is (arg <c>connection</c>).</summary>
    public const string UpgradeCanaryNotConnected = "irt.upgrade.canary_not_connected";

    /// <summary>A request is approved by someone else than who asked (CFG §7.1).</summary>
    public const string ApprovalSelfForbidden = "config.approval.self_forbidden";

    /// <summary>No upgrade of the connection is under way.</summary>
    public const string UpgradeNotInProgress = "irt.upgrade.not_in_progress";

    /// <summary>Connections change only through an approved publication (<c>Configuration:ApprovalRequiredFor</c>).</summary>
    public const string UpgradeApprovalRequired = "irt.upgrade.approval_required";

    /// <summary>A version a running upgrade may go back to cannot be disabled (args <c>package</c>, <c>version</c>).</summary>
    public const string PackageInUpgrade = "irt.package.in_upgrade";

    /// <summary>The connection already runs the requested version.</summary>
    public const string UpgradeSameVersion = "irt.upgrade.same_version";
    public const string SecretRequired = "irt.connection.secret_required";
    public const string SecretUnknown = "irt.connection.secret_unknown";
    public const string LocationUnknown = "irt.connection.location_unknown";
    public const string NotSupported = "irt.connection.not_supported";
    public const string InventoryInvalid = "irt.inventory.invalid";
    public const string DiagnosticActionUnknown = "irt.connection.action_unknown";
    public const string ConfirmationRequired = "irt.connection.confirmation_required";
#pragma warning restore CS1591

    internal static Error NotStored(PackageId id, SemVersion version) =>
        Error.Create(ErrorKind.Unavailable, PackageNotStored, ("package", id.Value), ("version", version.ToString()));

    internal static Error InUse(PackageId id, SemVersion version, int count) =>
        Error.Conflict(PackageInUse, ("package", id.Value), ("version", version.ToString()), ("count", count));

    internal static Error Builtin(PackageId id, SemVersion version) =>
        Error.Unprocessable(PackageBuiltin, ("package", id.Value), ("version", version.ToString()));

    /// <summary>Package version (or connector) not in the catalogue.</summary>
    /// <param name="id">The package id.</param>
    /// <param name="version">The version, when one was asked for.</param>
    /// <returns>The error.</returns>
    public static Error NotFound(PackageId id, string? version = null) =>
        Error.NotFound(PackageNotFound, ("package", id.Value), ("version", version));

    /// <summary>The package version is not usable (invalid or removed).</summary>
    /// <param name="id">The package id.</param>
    /// <param name="version">The version.</param>
    /// <returns>The error.</returns>
    public static Error NotActive(PackageId id, string version) =>
        Error.Unprocessable(PackageNotActive, ("package", id.Value), ("version", version));

    /// <summary>The archive is refused (spec IRT §4.3 step 1).</summary>
    /// <param name="reason">Why: <c>path</c>, <c>symlink</c>, <c>tooManyFiles</c>, <c>tooLarge</c>, <c>compressionRatio</c>, <c>duplicate</c>, <c>unreadable</c>.</param>
    /// <param name="entry">The entry, when one is at fault.</param>
    /// <returns>The error.</returns>
    public static Error UnsafeArchive(string reason, string? entry = null) =>
        Error.Create(ErrorKind.Validation, PackageUnsafeArchive, ("reason", reason), ("entry", entry));

    /// <summary>The connection does not exist.</summary>
    /// <param name="id">The connection.</param>
    /// <returns>The error.</returns>
    public static Error ConnectionNotFoundError(ConnectionId id) =>
        Error.NotFound(ConnectionNotFound, ("connection", id.Value.ToString("D")));

    /// <summary>The connection still has servers: it goes with them or not at all (§7.1).</summary>
    /// <param name="servers">How many servers it has.</param>
    /// <param name="devices">How many devices they have.</param>
    /// <returns>The error.</returns>
    public static Error NotEmpty(int servers, int devices) =>
        Error.Create(ErrorKind.Conflict, ConnectionNotEmpty, ("servers", servers), ("devices", devices));

    /// <summary>The operation needs a running connection.</summary>
    /// <param name="id">The connection.</param>
    /// <param name="state">Its state.</param>
    /// <returns>The error.</returns>
    public static Error NotRunning(ConnectionId id, string state) =>
        Error.Unprocessable(ConnectionNotRunning, ("connection", id.Value.ToString("D")), ("state", state));

    /// <summary>The host mode is not available (M1: isolated and remote).</summary>
    /// <param name="hostMode">The host mode.</param>
    /// <returns>The error.</returns>
    public static Error HostModeUnavailable(string hostMode) =>
        Error.Unprocessable(HostUnavailable, ("hostMode", hostMode));

    /// <summary>A connection store limit is exceeded.</summary>
    /// <param name="limit"><c>value</c> (per key) or <c>total</c>.</param>
    /// <param name="max">The limit in bytes.</param>
    /// <returns>The error.</returns>
    public static Error StoreLimitExceeded(string limit, int max) =>
        Error.Create(ErrorKind.Validation, StoreLimit, ("limit", limit), ("max", max));

    /// <summary>The upload file name is refused.</summary>
    /// <param name="fileName">The name.</param>
    /// <returns>The error.</returns>
    public static Error FileNameInvalid(string fileName) =>
        Error.Create(ErrorKind.Validation, PackageFileNameInvalid, ("fileName", fileName));
}
