using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Integrations.Contracts;

/// <summary>What an upgrade of a connection would do (IRT §11).</summary>
/// <param name="FromVersion">The version the connection runs.</param>
/// <param name="ToVersion">The requested version.</param>
/// <param name="Settings">The settings as the requested version would get them.</param>
public sealed record UpgradePreview(SemVersion FromVersion, SemVersion ToVersion, JsonElement Settings);

/// <summary>Package upgrades of connections (IRT §11).</summary>
public interface IConnectionUpgrades
{
    /// <summary>
    /// Checks an upgrade without touching the connection: the version is active and serves the server type and host mode, the
    /// settings migrate and are valid for it, and the secrets it requires are there.
    /// </summary>
    /// <param name="id">The connection.</param>
    /// <param name="toVersion">The requested package version.</param>
    /// <param name="secretValues">Secrets the upgrade would add, plain; only their presence and names are checked, nothing is stored.</param>
    /// <returns>
    /// The preview, or <c>irt.connection.not_found</c>, <c>irt.upgrade.same_version</c>, <c>irt.package.not_found</c>,
    /// <c>irt.package.not_active</c>, <c>irt.upgrade.migration_failed</c> or the field errors of the settings and secrets.
    /// </returns>
    Result<UpgradePreview> Check(ConnectionId id, SemVersion toVersion, IReadOnlyDictionary<string, string> secretValues);

    /// <summary>
    /// Starts an upgrade and returns at once; the node that runs the connection carries it out, rolling back when the new version
    /// does not prove itself. It survives a restart of the node.
    /// </summary>
    /// <param name="id">The connection (enabled).</param>
    /// <param name="toVersion">The requested package version.</param>
    /// <param name="secretValues">Secrets the new version needs, plain; stored in the vault.</param>
    /// <param name="ctx">Who and why.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The upgrade, or the refusals of <see cref="Check"/>, <c>irt.upgrade.in_progress</c>, <c>irt.upgrade.approval_required</c>.</returns>
    Task<Result<ConnectionUpgrade>> StartUpgradeAsync(ConnectionId id, SemVersion toVersion, IReadOnlyDictionary<string, string> secretValues, ChangeContext ctx, CancellationToken ct);

    /// <summary>Gives up an upgrade under way: the connection goes back to its version.</summary>
    /// <param name="id">The connection.</param>
    /// <param name="ctx">Who and why.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Success, or <c>irt.upgrade.not_in_progress</c>.</returns>
    Task<Result> CancelUpgradeAsync(ConnectionId id, ChangeContext ctx, CancellationToken ct);

    /// <summary>Gets the newest upgrade of a connection.</summary>
    /// <param name="id">The connection.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The upgrade; <see langword="null"/> when there was none.</returns>
    Task<ConnectionUpgrade?> GetUpgradeAsync(ConnectionId id, CancellationToken ct);
}
