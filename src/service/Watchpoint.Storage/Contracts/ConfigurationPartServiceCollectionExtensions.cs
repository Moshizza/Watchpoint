using Microsoft.Extensions.DependencyInjection;

namespace Watchpoint.Storage.Contracts;

/// <summary>Registration of what a module keeps in memory of the configuration (spec STO §7.4).</summary>
public static class ConfigurationPartServiceCollectionExtensions
{
    /// <summary>Has a module read a part of the configuration again when another node changed it (<see cref="IConfigurationPart"/>).</summary>
    /// <param name="services">The services.</param>
    /// <param name="part">The part (<see cref="ConfigurationParts"/>).</param>
    /// <param name="reload">Reads the part again and puts it in force.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddConfigurationPart(this IServiceCollection services, string part, Func<IServiceProvider, CancellationToken, Task> reload)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(part);
        ArgumentNullException.ThrowIfNull(reload);
        return services.AddSingleton<IConfigurationPart>(sp => new Delegated(part, ct => reload(sp, ct)));
    }

    private sealed class Delegated(string part, Func<CancellationToken, Task> reload) : IConfigurationPart
    {
        public string Part => part;

        public Task ReloadAsync(CancellationToken ct) => reload(ct);
    }
}
