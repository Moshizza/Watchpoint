using System.Text.Json;
using Watchpoint.Events.Contracts;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;

namespace Watchpoint.Events.Internal;

/// <summary>The system events of the modules that exist in M2 (spec EVT §6); later modules register their own.</summary>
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
    }

    private static void Add(ISystemEventCatalogue catalogue, string kind, Severity severity, params (string Name, string Type)[] fields) =>
        Add(catalogue, kind, severity, fields, []);

    private static void Add(ISystemEventCatalogue catalogue, string kind, Severity severity, (string Name, string Type) field, string[] personal) =>
        Add(catalogue, kind, severity, [field], personal);

    private static void Add(ISystemEventCatalogue catalogue, string kind, Severity severity, (string Name, string Type)[] fields, string[] personal)
    {
        var properties = fields.ToDictionary(f => f.Name, f => new { type = f.Type });
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties });
        catalogue.Register(new SystemEventDefinition(kind, severity, new ParameterSchema(schema), $"events.{kind}.title", personal, DeviceBound: false));
    }
}
