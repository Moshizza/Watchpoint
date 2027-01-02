using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Documents.Library;
using Watchpoint.Registry.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Integrations.Internal;

/// <summary>
/// Who changes packages and connections by hand, in the audit trail (spec AUD §4.1, IRT §4.6, §10). The act is done when it is
/// written here: it does not fail because the audit does, its entry waits.
/// </summary>
internal sealed class IntegrationAudit(TimeProvider time, ILogger<IntegrationAudit> logger, IAuditSink? sink = null, IAuditActors? actors = null) : IAuditQueueStatistics, IAsyncDisposable
{
    /// <summary>The most fields that an entry names. Their number is always there.</summary>
    internal const int MostFields = 50;

    private readonly AuditOutbox _outbox = new(sink, time, ex => IntegrationLog.ActNotAudited(logger, ex), (action, lost) => IntegrationLog.ActsLost(logger, action, lost));

    /// <inheritdoc />
    public AuditQueueBacklog Read() => _outbox.Read();

    /// <summary>Somebody uploaded a package, which the site has now or refused.</summary>
    public void Uploaded(UserId actor, Result<PackageInfo> result)
    {
        if (!result.TryGetValue(out var package, out var error))
        {
            // What is no package at all has no name but that of its file, which may say anything.
            Package("integrations.packageInstalled", actor, error.Args.GetValueOrDefault("package") as string, error.Args.GetValueOrDefault("version") as string, error.Code.Value);
            return;
        }

        var refused = package.State == PackageState.Invalid ? package.Problems.FirstOrDefault(p => p.Severity == ProblemSeverity.Error)?.Code.Value ?? IntegrationErrors.PackageUnreadable : null;
        Package("integrations.packageInstalled", actor, package.Id.Value, package.Version.ToString(), refused);
    }

    /// <summary>A package was found in the folder of this node, and is now that of the whole site. Who put it there is not known.</summary>
    public void Found(PackageId package, string version) => Package("integrations.packageInstalled", null, package.Value, version, null);

    /// <summary>Somebody removed a package from the site, or was refused.</summary>
    public void Removed(UserId actor, PackageId package, string version, Result result) =>
        Package("integrations.packageRemoved", actor, package.Value, version, result.IsSuccess ? null : result.Error.Code.Value);

    /// <summary>Somebody switched a package version on or off for the site.</summary>
    public void Switched(UserId actor, PackageId package, string version, bool enabled) => Add(
        enabled ? "integrations.packageEnabled" : "integrations.packageDisabled", AuditOutcome.Success, enabled ? AuditSeverity.Normal : AuditSeverity.Sensitive,
        actor, "integrations", [new AuditObjectRef("package", null)], new JsonObject { ["package"] = package.Value, ["version"] = version });

    /// <summary>Somebody created a connection.</summary>
    public void Created(Connection connection, ChangeContext ctx) => Add(
        "integrations.connectionCreated", AuditOutcome.Success, AuditSeverity.Normal, ctx.Actor, ctx.Origin, [new AuditObjectRef("connection", connection.Id.Value)],
        new JsonObject
        {
            ["package"] = connection.PackageId.Value, ["version"] = connection.PackageVersion.ToString(), ["serverType"] = connection.ServerType, ["enabled"] = connection.Enabled,
        });

    /// <summary>Somebody changed a connection: the fields, no value. Switched on or off is an entry of its own.</summary>
    public void Updated(Connection before, Connection after, ChangeContext ctx)
    {
        string[] fields =
        [
            .. LocalizedNameJsonConverter.ToJson(before.Name) == LocalizedNameJsonConverter.ToJson(after.Name) ? Array.Empty<string>() : ["name"],
            .. Settings(before.Settings, after.Settings),
            .. before.Secrets.Keys.Union(after.Secrets.Keys).Where(k => !before.Secrets.TryGetValue(k, out var had) || !after.Secrets.TryGetValue(k, out var has) || had != has)
                .Order(StringComparer.Ordinal).Select(k => "secrets." + k),
            .. before.LocationId == after.LocationId ? Array.Empty<string>() : ["locationId"],
            .. before.AutoImport == after.AutoImport ? Array.Empty<string>() : ["autoImport"],
            .. before.HostMode == after.HostMode ? Array.Empty<string>() : ["hostMode"],
            .. before.HostId == after.HostId ? Array.Empty<string>() : ["hostId"],
            .. before.DescribeInterval == after.DescribeInterval ? Array.Empty<string>() : ["describeInterval"],
        ];
        if (fields.Length > 0)
        {
            Add("integrations.connectionUpdated", AuditOutcome.Success, AuditSeverity.Sensitive, ctx.Actor, ctx.Origin, [new AuditObjectRef("connection", after.Id.Value)],
                new JsonObject { ["fields"] = new JsonArray([.. fields.Take(MostFields).Select(f => (JsonNode)f)]), ["fieldCount"] = fields.Length });
        }
    }

    /// <summary>Somebody deleted a connection. It ends once, so its id is that of the record: a deletion that two nodes found out about is one entry.</summary>
    public void Deleted(Connection connection, int servers, int devices, ChangeContext ctx) => Add(
        "integrations.connectionDeleted", AuditOutcome.Success, AuditSeverity.Sensitive, ctx.Actor, ctx.Origin, [new AuditObjectRef("connection", connection.Id.Value)],
        new JsonObject
        {
            ["package"] = connection.PackageId.Value, ["version"] = connection.PackageVersion.ToString(), ["servers"] = servers, ["devices"] = devices,
        }, connection.Id.Value);

    /// <summary>Somebody enabled, disabled or restarted a connection.</summary>
    public void Connection(string action, ConnectionId connection, UserId? actor, string origin) => Add(
        action, AuditOutcome.Success, action == "integrations.connectionDisabled" ? AuditSeverity.Sensitive : AuditSeverity.Normal,
        actor, origin, [new AuditObjectRef("connection", connection.Value)], null);

    public ValueTask DisposeAsync() => _outbox.DisposeAsync();

    /// <summary>The names of the settings that differ, those of the first level.</summary>
    private static IEnumerable<string> Settings(JsonElement before, JsonElement after)
    {
        if (before.ValueKind != JsonValueKind.Object || after.ValueKind != JsonValueKind.Object)
        {
            return JsonElement.DeepEquals(before, after) ? [] : ["settings"];
        }

        return before.EnumerateObject().Concat(after.EnumerateObject()).Select(p => p.Name).Distinct(StringComparer.Ordinal)
            .Where(name => !before.TryGetProperty(name, out var had) || !after.TryGetProperty(name, out var has) || !JsonElement.DeepEquals(had, has))
            .Order(StringComparer.Ordinal).Select(name => "settings." + name);
    }

    private void Package(string action, UserId? actor, string? package, string? version, string? refused)
    {
        var details = new JsonObject { ["package"] = package, ["version"] = version, ["source"] = actor is null ? "folder" : "upload" };
        if (action == "integrations.packageRemoved")
        {
            details.Remove("source");
        }

        if (refused is not null)
        {
            details["code"] = refused;
        }

        Add(action, refused is null ? AuditOutcome.Success : AuditOutcome.Failure, AuditSeverity.Sensitive, actor, "integrations", [new AuditObjectRef("package", null)], details);
    }

    private void Add(string action, AuditOutcome outcome, AuditSeverity severity, UserId? actor, string origin, IReadOnlyList<AuditObjectRef> objects, JsonObject? details,
        Guid? recordId = null)
    {
        if (_outbox.IsActive)
        {
            _outbox.Add(new AuditRecord(new AuditAction(action), outcome, actor is { } user ? actors.Of(user.Value) : AuditActor.System(origin), objects, null,
                details is null ? null : JsonSerializer.SerializeToElement(details), severity, null, time.GetUtcNow(), recordId));
        }
    }
}
