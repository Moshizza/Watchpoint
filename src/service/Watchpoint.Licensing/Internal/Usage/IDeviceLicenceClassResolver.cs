using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;

namespace Watchpoint.Licensing.Internal.UsageCalculation;

/// <summary>Resolves a device's type to its licence class weight, for the <c>deviceUnits</c> quota (spec LIC §6).</summary>
internal interface IDeviceLicenceClassResolver
{
    /// <summary>Gets the licence class of a device type, or <see langword="null"/> when the type is unknown.</summary>
    /// <param name="type">The device's type reference.</param>
    /// <returns>The licence class, or <see langword="null"/>.</returns>
    LicenceClass? Resolve(TypeRef type);

    /// <summary>Gets the category of a device type, or <see langword="null"/> when the type is unknown.</summary>
    /// <param name="type">The device's type reference.</param>
    /// <returns>The category, or <see langword="null"/>.</returns>
    Category? CategoryOf(TypeRef type);
}

/// <summary><see cref="IDeviceLicenceClassResolver"/> backed by the Model module's type catalogue.</summary>
/// <param name="typeCatalog">The type catalogue.</param>
internal sealed class TypeCatalogLicenceClassResolver(ITypeCatalog typeCatalog) : IDeviceLicenceClassResolver
{
    /// <inheritdoc />
    public LicenceClass? Resolve(TypeRef type) => typeCatalog.Get(type) is { IsSuccess: true } result ? result.Value.LicenceClass : null;

    /// <inheritdoc />
    public Category? CategoryOf(TypeRef type) => typeCatalog.Get(type) is { IsSuccess: true } result ? result.Value.Category : null;
}
