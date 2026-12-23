using Watchpoint.Events.Contracts;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Events.Internal;

/// <summary>
/// The system events of the modules that do not reference EVT (spec EVT §6); the others declare theirs with
/// <see cref="SystemEventServiceCollectionExtensions.AddSystemEvents"/>.
/// </summary>
internal static class InitialCatalogue
{
    /// <summary>Registers the initial definitions.</summary>
    /// <param name="catalogue">The catalogue.</param>
    public static void Register(ISystemEventCatalogue catalogue)
    {
        ArgumentNullException.ThrowIfNull(catalogue);
        Add(catalogue, "identity.signedIn", Severity.Normal, ("user", "string"), personal: ["user"]);
        Add(catalogue, "identity.signInFailed", Severity.Warning, ("user", "string"), personal: ["user"]);
        Add(catalogue, "identity.accountLocked", Severity.Warning, ("user", "string"), personal: ["user"]);
        Add(catalogue, "identity.breakGlassUsed", Severity.Fault, ("user", "string"), personal: ["user"]);
        Add(catalogue, "integrations.connectionStateChanged", Severity.Normal, ("connection", "string"), ("state", "string"));
        Add(catalogue, "integrations.connectionFaulted", Severity.Fault, ("connection", "string"), ("reason", "string"));
        Add(catalogue, "integrations.hostCrashLoop", Severity.Fault, ("host", "string"), ("group", "string"), ("cooldownSeconds", "integer"));
        Add(catalogue, "integrations.packageInstalled", Severity.Normal, ("package", "string"), ("version", "string"));
        Add(catalogue, "pipeline.flooding", Severity.Warning, ("connection", "string"), ("pending", "integer"));
        Add(catalogue, "host.childProcessFailed", Severity.Fault, ("process", "string"), ("exitCode", "integer"));
        Add(catalogue, "history.lagWarning", Severity.Warning, ("consumer", "string"), ("lagSeconds", "integer"));
        Add(catalogue, "rights.changed", Severity.Normal, ("userIds", "string"));
    }

    private static void Add(ISystemEventCatalogue catalogue, string kind, Severity severity, params (string Name, string Type)[] fields) =>
        catalogue.Register(SystemEventDefinition.Create(kind, severity, [], fields));

    private static void Add(ISystemEventCatalogue catalogue, string kind, Severity severity, (string Name, string Type) field, string[] personal) =>
        catalogue.Register(SystemEventDefinition.Create(kind, severity, personal, field));
}
