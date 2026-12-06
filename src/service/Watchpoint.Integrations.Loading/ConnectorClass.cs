using Watchpoint.Integration.Abstractions;

namespace Watchpoint.Integrations.Loading;

/// <summary>Connector classes as manifests name them: <c>Assembly::Namespace.Type</c> (spec IRT §5).</summary>
public static class ConnectorClass
{
    /// <summary>Splits a connector class into its assembly simple name and type name.</summary>
    /// <param name="connectorClass">The class (<c>Assembly::Namespace.Type</c>).</param>
    /// <returns>The assembly and the type (empty when the class has no <c>::</c>).</returns>
    public static (string Assembly, string Type) Split(string connectorClass)
    {
        ArgumentNullException.ThrowIfNull(connectorClass);
        var parts = connectorClass.Split("::", 2);
        return parts.Length == 2 ? (parts[0], parts[1]) : (connectorClass, string.Empty);
    }

    /// <summary>Creates an instance of a connector class in a package's load context.</summary>
    /// <param name="context">The package's load context.</param>
    /// <param name="connectorClass">The class (<c>Assembly::Namespace.Type</c>).</param>
    /// <returns>The new connector.</returns>
    /// <exception cref="InvalidOperationException">The class is missing or is not a connector (the code check prevents this for verified packages).</exception>
    public static IConnector Create(PackageLoadContext context, string connectorClass)
    {
        ArgumentNullException.ThrowIfNull(context);
        var (assemblyName, typeName) = Split(connectorClass);
        var type = context.LoadPackageAssembly(assemblyName)?.GetType(typeName, throwOnError: false)
            ?? throw new InvalidOperationException($"Connector class {connectorClass} not found.");
        return Activator.CreateInstance(type) as IConnector
            ?? throw new InvalidOperationException($"{connectorClass} does not implement IConnector.");
    }
}
