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
        // The identity module names the user by id; the login is there for the journal.
        Add(catalogue, "identity.signedIn", Severity.Normal, ["user"], ["user", "userId"], ("user", "string"), ("userId", "string"));
        Add(catalogue, "identity.signInFailed", Severity.Warning, ["user"], ["user", "userId"], ("user", "string"), ("userId", "string"));
        Add(catalogue, "identity.accountLocked", Severity.Warning, ["user"], ["user", "userId"], ("user", "string"), ("userId", "string"));
        Add(catalogue, "identity.breakGlassUsed", Severity.Fault, ["user"], ["user", "userId"], ("user", "string"), ("userId", "string"));
        Add(catalogue, "integrations.connectionStateChanged", Severity.Normal, [], ["connection"], ("connection", "string"), ("state", "string"));
        Add(catalogue, "integrations.connectionFaulted", Severity.Fault, [], ["connection"], ("connection", "string"), ("reason", "string"));
        Add(catalogue, "integrations.hostCrashLoop", Severity.Fault, [], ["host"], ("host", "string"), ("group", "string"), ("cooldownSeconds", "integer"));
        Add(catalogue, "integrations.packageInstalled", Severity.Normal, [], ["package", "version"], ("package", "string"), ("version", "string"));
        Add(catalogue, "pipeline.flooding", Severity.Warning, [], ["connection"], ("connection", "string"), ("pending", "integer"));
        Add(catalogue, "host.childProcessFailed", Severity.Fault, [], ["process"], ("process", "string"), ("exitCode", "integer"));
        Add(catalogue, "history.lagWarning", Severity.Warning, [], ["consumer"], ("consumer", "string"), ("lagSeconds", "integer"));
        Add(catalogue, "eventLog.recordsLost", Severity.Fault, [], ["stream"], ("stream", "string"), ("oldPosition", "integer"), ("newPosition", "integer"));
        Add(catalogue, "eventLog.replaced", Severity.Fault, [], ["stream"], ("stream", "string"), ("newestHad", "string"), ("newestNow", "string"));
        Add(catalogue, "eventLog.notRecorded", Severity.Fault, [], ["node"], ("node", "string"), ("count", "integer"), ("from", "string"), ("to", "string"));
        Add(catalogue, "automations.runsInterrupted", Severity.Fault, [], ["automations"], ("runs", "integer"), ("automations", "string"));
        Add(catalogue, "automations.runNotResumed", Severity.Warning, [], ["automation"], ("automation", "string"), ("run", "string"), ("steps", "integer"), ("next", "string"), ("minutes", "integer"));
        Add(catalogue, "scripts.suspended", Severity.Fault, [], ["script"], ("script", "string"), ("failures", "integer"));
        Add(catalogue, "scripts.notDeployed", Severity.Fault, [], ["script"], ("script", "string"), ("version", "integer"), ("reason", "string"));
        Add(catalogue, "rights.changed", Severity.Normal, [], ["userIds"], ("userIds", "string"));
    }

    private static void Add(ISystemEventCatalogue catalogue, string kind, Severity severity, string[] personal, string[] about, params (string Name, string Type)[] fields) =>
        catalogue.Register(SystemEventDefinition.Create(kind, severity, personal, fields).About(about));
}
