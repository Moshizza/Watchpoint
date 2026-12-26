using Watchpoint.Audit;
using Watchpoint.Audit.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Host.Modules;

/// <summary>
/// Audit module (spec AUD, HST §5.2): the hash-chained audit trail. It replaces the log-only audit sinks of the other modules,
/// verifies the chain in the background and serves the <c>/api/v1/audit</c> endpoints.
/// </summary>
public sealed class AuditModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Audit";

    /// <inheritdoc />
    /// <exception cref="InvalidSettingsException">An <c>Audit</c> setting is out of range (exit code 78).</exception>
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            services.AddSingleton<IAuditLabelResolver>(sp => new AuditObjectNames(sp.GetService<IConfigObjectNames>()));
            services.AddWatchpointAudit(context.Configuration, context.Node.Node.Id.ToString("D"), context.Paths.Data);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidSettingsException(Name, ex.Message);
        }
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapAuditEndpoints();
}

/// <summary>The names of audited objects, from the configuration (spec AUD §7, CFG §7.5).</summary>
/// <param name="names">The names, or <see langword="null"/> on a node without configuration.</param>
public sealed class AuditObjectNames(IConfigObjectNames? names) : IAuditLabelResolver
{
    /// <inheritdoc />
    public async ValueTask<IReadOnlyDictionary<(string Type, Guid Id), AuditObjectLabel>> ResolveAsync(
        IReadOnlyCollection<(string Type, Guid Id)> objects, AuditReader reader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(reader);
        if (names is null)
        {
            return new Dictionary<(string Type, Guid Id), AuditObjectLabel>();
        }

        var found = await names.ResolveAsync(UserId.From(reader.User), reader.Language, [.. objects.Select(Reference)], ct).ConfigureAwait(false);
        return objects.Where(o => found.ContainsKey(Reference(o))).ToDictionary(o => o, o => new AuditObjectLabel(found[Reference(o)].Name, found[Reference(o)].Deleted));
    }

    /// <inheritdoc />
    public string ActionLabel(AuditAction action, string language) => action.Value;

    /// <summary>Some modules name an object in the audit shorter than its configuration type.</summary>
    private static ConfigObjectRef Reference((string Type, Guid Id) audited) => new(
        audited.Type switch
        {
            "user" => "identity.user",
            "connection" => "integrations.connection",
            "device" => "registry.device",
            _ => audited.Type,
        },
        audited.Id);
}
