using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Upgrades;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Documents;

namespace Watchpoint.Integrations.Internal.Connections;

/// <summary>Package upgrades of connections (IRT §11).</summary>
internal sealed partial class ConnectionManager
{
    public Result<UpgradePreview> Check(ConnectionId id, SemVersion toVersion, IReadOnlyDictionary<string, string> secretValues)
    {
        ArgumentNullException.ThrowIfNull(toVersion);
        ArgumentNullException.ThrowIfNull(secretValues);
        if (!Get(id).TryGetValue(out var current, out var error))
        {
            return error;
        }

        if (current.PackageVersion == toVersion)
        {
            return Error.Unprocessable(IntegrationErrors.UpgradeSameVersion, ("version", toVersion.ToString()));
        }

        if (!ResolvePackage(current.PackageId, toVersion).TryGetValue(out var target, out error))
        {
            return error;
        }

        var fields = new List<FieldError>();
        var schema = CheckConnector(target, current.ServerType, fields);
        if (schema is null)
        {
            return CommonErrors.ValidationFailed(fields);
        }

        if (CheckHostMode(target, current.HostMode) is { } refused)
        {
            return refused;
        }

        var admitted = _admission.Admit(target, current.ServerType);
        if (!admitted.IsSuccess)
        {
            return admitted.Error;
        }

        if (!_packages.GetSettingsMigrations(target.Id, toVersion, current.ServerType).TryGetValue(out var migrations, out error)
            || !SettingsMigrator.Migrate(migrations, current.Settings, current.PackageVersion, toVersion).TryGetValue(out var settings, out error))
        {
            return error;
        }

        CheckSettings(schema, settings, fields);
        // Unknown names among what is given; a required field must be stored already or be given. A field the version no
        // longer declares stays stored: going back needs it.
        CheckSecrets(schema, secretValues, creating: false, fields);
        foreach (var field in schema.Secrets.Where(s => s.Required && !current.Secrets.ContainsKey(s.Id) && !secretValues.ContainsKey(s.Id)))
        {
            fields.Add(FieldError.Create("/secrets/" + field.Id, ErrorCode.FromTrusted(IntegrationErrors.SecretRequired)));
        }

        return fields.Count > 0 ? CommonErrors.ValidationFailed(fields) : new UpgradePreview(current.PackageVersion, toVersion, settings);
    }

    private SemVersion? AvailableUpdate(Connection connection) =>
        _packages.List()
            .Where(p => p.Id == connection.PackageId && p.State == PackageState.Active && p.Version > connection.PackageVersion
                && p.Connectors.Any(c => c.ServerType == connection.ServerType))
            .Max(p => p.Version);
}
